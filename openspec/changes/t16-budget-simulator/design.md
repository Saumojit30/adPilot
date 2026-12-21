# T16 design — Budget Reallocation Simulator

## 1. Shape

```
Browser ──GET /api/v1/simulations/baseline?days=30──▶ Api
Api ──tenant-scoped daily channel rows──▶ SQL Server (RLS)
Api ──cache lookup v1:sim:{org}:{gen}:{days}:{hash}──▶ Redis
Api ──miss──▶ POST ai-service/internal/simulations/fit {rows}
Browser ──POST /api/v1/simulations/project──▶ Api
Api ──curves + allocations──▶ POST ai-service/internal/simulations/project
Browser ──POST /api/v1/simulations/scenarios──▶ Api recomputes, persists, audits
```

Responsibilities are strict:

- **.NET** is the only component that knows the tenant.
  It reads history through the ambient tenant context,
  validates every bound, owns the Redis cache, calls
  ai-service, persists scenarios, and audits decisions.
- **ai-service** is a stateless math function. It
  receives anonymous daily rows or fitted parameters,
  returns fitted parameters or projections, and holds no
  database credential, no tenant identifier, and no
  user/report token.
- **Vue** renders and debounces. It never fits curves,
  never invents projected figures, and treats every
  money value as a decimal string (integer cents for
  slider state, §8).

Model version is `sim-v1`. Any change to fitting,
fallback, confidence, bounds, or optimizer semantics
bumps the model version and therefore the cache hash.

## 2. Historical data and baseline

Window: `days ∈ {30, 60, 90}`, default 30, ending
yesterday UTC (T7/T9 default-range rule). The response
states the resolved `from`/`to`; clients do not supply
arbitrary ranges in v1.

One query through `TenantScopedSql` (injected
`@OrganizationId`, composite tenant joins, RLS
backstop, exactly the `SqlAnalyticsStore` pattern):

```sql
SELECT m.MetricDate, c.Channel,
       SUM(m.Spend * m.FxRate)           AS Spend,
       SUM(m.ConversionValue * m.FxRate) AS Revenue,
       SUM(m.Conversions)                AS Conversions
FROM DailyCampaignMetric m
JOIN Campaign c
  ON c.OrganizationId = m.OrganizationId AND c.Id = m.CampaignId
WHERE m.OrganizationId = @OrganizationId
  AND m.MetricDate >= @From AND m.MetricDate <= @To
GROUP BY m.MetricDate, c.Channel
```

Channels are the distinct channels with an ad account
in the organization (any status, T7 channels rule),
zero-filled when no metric rows fall in the window. A
channel with no account is absent, never invented; a
channel with an account but no data is present with
`confidence:"low"`, a `no_data` warning, zero bounds,
and a disabled slider.

Baseline facts per channel, computed in .NET with
`decimal` from additive sums (ratios derived, never
stored — T7 rule):

- `currentDailySpend/Revenue/Conversions` = window sum
  ÷ window calendar days. Calendar-day denominator is
  deliberate: it is the average daily budget the org
  actually ran, including zero/paused days.
- `currentRoas` = revenue sum ÷ spend sum, `null` when
  spend is zero.
- `historicalMaxDailySpend`, `nonZeroSpendDays`,
  `dataDays` (days with any metric row), and coverage
  (`dataDays / days`) for confidence and warnings.
- `recommendedMinDailySpend` /
  `recommendedMaxDailySpend` = 50% / 150% of current
  daily spend (zero when current is zero). These are
  the optimizer bounds and the default slider range.
- `hardMaxDailySpend` = max(3 × current daily spend,
  recommended max). Custom exploration may exceed the
  recommended range up to the hard max; beyond it the
  API rejects. Extrapolation warnings (§5) fire well
  before the hard max.

Freshness mirrors analytics: `asOfUtc`, `lastSyncUtc`,
`isStale` (>36h) merged outside the cached payload so
staleness never lags the TTL. A stale baseline carries
a `stale_data` warning on baseline and projection.

## 3. Curve fitting (ai-service)

Per channel, two curves with the same method: revenue
and conversions as functions of daily spend,

```
R(s) = a · s^b,   a > 0,  0 < b ≤ 1
```

Fit by log-linear OLS with numpy:
`log R = log a + b · log s` over days with spend > 0
and outcome > 0. The epsilon in the user-supplied
`a·(s+ε)^b` form is unnecessary once zero days are
excluded from the fit; projection at `s = 0` is defined
as 0 for power curves.

Guardrails, in order:

1. **Sparse fallback**: fewer than 14 usable days
   (spend > 0 and outcome > 0), or spend coefficient of
   variation below 0.05 (no spend variation to learn
   from), falls back to a flat linear model
   `R(s) = roas · s` using window totals,
   `modelType:"linear_fallback"`, `confidence:"low"`,
   warning `sparse_data`. A channel with zero spend or
   zero outcome gets `modelType:"no_data"`, all-zero
   projections, and cannot receive allocation above its
   zero hard max.
2. **Outlier pass**: after the first OLS fit, points
   with absolute log-residual above 3σ are excluded
   once and the curve refit, provided at least 14 points
   remain. `excludedDays` is reported; exclusion is
   never silent. This bounds seeded/real anomaly-day
   distortion without iterative data cleaning.
3. **Exponent sanity**: fitted `b > 1` is clamped to
   `b = 1` with warning `saturation_not_observed` and
   confidence capped at medium — the data shows no
   diminishing returns in-window, so the model must not
   invent them. Fitted `b < 0.05` is implausible for a
   spend response and falls back to linear/low with
   warning `implausible_curve`.
4. **Confidence**: high requires ≥28 usable days,
   R² ≥ 0.70, and no clamp/fallback; medium requires
   ≥14 usable days and R² ≥ 0.30; otherwise low.
   Channel confidence is the worse of revenue and
   conversions confidence. Confidence is always present
   in baseline, projection, and saved snapshots.

Fit output per channel (internal payload; coefficients
are decimal strings, counts are integers):

```json
{
  "channel": "google",
  "revenueModel": {
    "modelType": "power",
    "a": "3.0412", "b": "0.9821", "r2": "0.9910",
    "usableDays": 30, "excludedDays": 1,
    "residualSigma": "0.0410", "confidence": "medium"
  },
  "conversionsModel": { "...": "..." },
  "confidence": "medium",
  "warnings": ["saturation_not_observed"]
}
```

The public baseline exposes model type, exponent, R²,
usable/excluded days, confidence, and warnings, but not
`a` — the scale coefficient is an internal fitting
artefact with currency-dependent units, not a product
figure.

## 4. Projection and optimizer (ai-service)

`POST /internal/simulations/project` receives fitted
curves, current allocations, proposed allocations (or
`mode:"optimize"` with total + recommended bounds), and
historical maxima. It returns per-channel projected
revenue/conversions, marginal ROAS
`R'(s) = a·b·s^(b−1)` (constant ROAS for linear
fallback; `null` at zero spend for power curves, where
the derivative is unbounded), totals, blended ROAS,
delta versus baseline, impact range, reasons, and
warnings.

**Impact range** (FR-7.2 expected impact): projected
revenue low/high from the fit residual sigma —
`projected × exp(±σ)` aggregated per channel, widened
to at least ±10% for low-confidence channels. It is an
honesty interval around an associational model, labelled
as such in UI copy, never a guarantee.

**Optimizer**: maximize total projected revenue subject
to `Σ sᵢ = total` and recommended bounds. Analytic
solution, no scipy: for power curves with `b < 1`,
marginal return decreases in spend, so the optimum
equalizes marginal ROAS across unfixed channels at a
shadow price λ found by bisection; channels clamp at
bounds and leave the free set. Linear/`b = 1` channels
are bang-bang: fill highest marginal return to its max
first. Deterministic tie-break is channel order
google → meta → amazon. The result is quantized to
cents with the residual cent assigned to the highest-
marginal channel not at its max, so allocations sum to
the total exactly as decimal strings. Infeasible bounds
(`Σ min > total` or `Σ max < total`) return a
structured `infeasible_bounds` error, never a silently
relaxed answer.

Reasons are generated from facts, not prose templates
with invented numbers: e.g. `highest_marginal_roas`,
`at_recommended_max`, `at_recommended_min`,
`low_confidence_excluded_from_growth` (optimizer never
increases a low-confidence/no-data channel above its
current allocation — uncertainty must not attract
budget). Every reason code maps to fixed UI copy.

## 5. Public API

All under `/api/v1`, RFC 9457 problems, correlation id
propagated Api → ai-service. Tenant and actor come from
JWT claims only; request DTOs carry no tenant/user/role
fields (architecture scan). No-org token → 403
`tenant.forbidden` (T3 rule). All money/conversions/
ratios/coefficients are decimal strings; counts and
window days are integers; channels are lowercase
strings.

| Endpoint | Permission | Behaviour |
|---|---|---|
| `GET /simulations/baseline?days=30` | `simulations.read` Viewer+ | Baseline facts + model summary + confidence/warnings per channel; freshness merged outside cache |
| `POST /simulations/project` | `simulations.read` Viewer+ | Custom or optimize projection; read-only, no audit row |
| `POST /simulations/scenarios` | `simulations.save` Analyst+ | Server recomputes projection, persists immutable snapshot + audit, 201 |
| `GET /simulations/scenarios` | `simulations.read` Viewer+ | Paged list, newest first, optional status filter |
| `GET /simulations/scenarios/{id}` | `simulations.read` Viewer+ | Snapshot detail; cross-tenant → identical 404 |
| `POST /simulations/scenarios/{id}/accept` | `simulations.save` Analyst+ | Saved → Accepted + audit; repeat accept idempotent; reject-after-accept 409 |
| `POST /simulations/scenarios/{id}/reject` | `simulations.save` Analyst+ | Saved → Rejected + audit; repeat reject idempotent; accept-after-reject 409 |

Projection is gated on the read permission because it
is a pure what-if over numbers a Viewer already sees on
the dashboard; saving and deciding are Analyst+,
matching the contract's accept/reject role. (Decision
§11.4.)

`POST /project` request:

```json
{
  "windowDays": 30,
  "totalDailyBudget": "4231.40",
  "mode": "custom",
  "allocations": [
    { "channel": "google", "dailySpend": "1600.00" },
    { "channel": "meta",   "dailySpend": "2631.40" }
  ]
}
```

Validation, all field-level 400s, nothing clamped
server-side:

- `windowDays ∈ {30,60,90}`; `mode ∈ {custom,optimize}`.
- `totalDailyBudget` decimal string, > 0, ≤ 3 × baseline
  total daily spend (exploration cap; baseline total
  zero → 409 `simulation.no_baseline_data`).
- Custom mode: allocations cover exactly the baseline
  channel set, each once; each `dailySpend` is a decimal
  string ≥ 0 and ≤ that channel's hard max; the sum
  equals `totalDailyBudget` exactly to the cent.
- Optimize mode: allocations must be absent; total must
  be feasible within recommended bounds, else 400
  `simulation.infeasible_bounds` with the feasible range
  in the problem detail.
- Unknown fields are rejected; decimal strings must
  parse invariantly with at most 2dp for money inputs.

Warnings vocabulary (structured codes, fixed UI copy):
`no_data`, `sparse_data`, `low_confidence`,
`saturation_not_observed`, `implausible_curve`,
`partial_coverage`, `stale_data`,
`extrapolation_beyond_historical_max` (allocation above
historical max daily spend),
`extrapolation_beyond_2x_historical_max` (above twice
it — the user-supplied threshold, kept as the stronger
warning), `at_recommended_min`, `at_recommended_max`,
`total_budget_changed` (total differs from baseline
total). Every projection response contains a warnings
array per channel and overall, empty only when truly
nothing applies.

ai-service unavailable on project/save → 503
`simulation.unavailable`; baseline serves from cache
when present, else the same 503. No .NET-side fallback
math duplicates the Python model.

## 6. Cache

Fitted curves + baseline facts are cached as one JSON
payload per org/window:

```
v1:sim:{orgId}:{generation}:{days}:{sha256(canonical)}
canonical = days | from | to | modelVersion
generation = value of v1:analytics:{orgId}:gen (T7)
```

Reusing T7's generation means the existing sync/
connect/disconnect invalidation hook orphans simulator
curves at the same moment as analytics aggregates — no
new invalidation path, no KEYS/SCAN. TTL is the T7
15-minute backstop (not the user draft's 1 hour;
generation is the correctness mechanism, TTL only
bounds orphan lifetime). Redis failure fails open:
baseline refits, project refits then projects. The org
id in the key is mandatory and first-class (T7 G2 rule);
a key without it is a cross-tenant leak. Cache payload
contains no tenant name, no credentials, and no raw
daily rows — only aggregates and fitted parameters.

## 7. Persistence and audit (recommended §11.1)

New tenant-owned entity `BudgetSimulationScenario`:

- `Id`, `OrganizationId`, `CreatedBy`, `Name`
  (≤120 chars, required), `WindowDays`, `FromDate`,
  `ToDate`, `Currency`, `TotalDailyBudget` (money),
  `Mode` (custom/optimize), `ModelVersion`.
- `AllocationsJson`, `BaselineJson`, `ProjectedJson`,
  `WarningsJson` — the exact decimal-string snapshot
  the server computed at save time. Immutable after
  creation; later syncs never rewrite history.
- `Status` Saved/Accepted/Rejected, `DecidedBy`,
  `DecidedUtc`, `CreatedUtc`.
- Composite tenant FKs/alternate key per T1 pattern;
  index `(OrganizationId, CreatedUtc)` and
  `(OrganizationId, Status)`; check constraints for
  status/mode/window/total > 0.
- Migration adds one RLS-protected table: predicates
  go 14 FILTER / 28 BLOCK → 15 / 30, verified in the
  offline script and Testcontainers. Offline
  `deploy/sql/initial-create.sql` regenerated.

Audit actions `simulation.scenario_saved`,
`simulation.scenario_accepted`,
`simulation.scenario_rejected`, written through the
single `IAuditWriter` door in the same transaction as
the mutation (fail-closed, T4 rule). Detail carries
scenario id, window, total, mode, and status transition
only — never allocations or projected figures. Baseline
and project calls write no audit rows.

The existing `BudgetPlan`/`BudgetChannelLimit`/
`Recommendation` tables are untouched in v1. A saved
scenario is not a budget plan and does not populate the
MCP `get_budget_recommendations` tool; that mapping is
deferred (§11.1 alternative B records the trade-off).

## 8. UI (`web/`)

Route `/simulator`, nav item "Budget simulator" gated
on `simulations.read`, task T16. Lazy-loaded view;
chart reuses the T9 ECharts chunk pattern.

- Header: window selector 30/60/90 (URL query state),
  currency, freshness/stale banner, model-confidence
  summary.
- KPI strip: baseline vs projected daily revenue,
  blended ROAS, conversions, with delta badges and the
  impact range under projected revenue. Colour rules
  follow T9 (revenue/ROAS/conversions up-good).
- Channel panel: one row per baseline channel —
  slider plus numeric input, current → new spend,
  marginal-return badge ("next unit returns ≈ X"),
  confidence pill, warning icons with fixed copy.
  No-data channels render disabled with the reason.
- Total lock: sliders redistribute to keep the total
  constant by default; "allow total change" toggle
  unlocks the total input (bounded by the API cap,
  validated server-side regardless).
- Actions: Apply Optimal Split (optimize projection,
  sliders animate to the result, bound-hit reasons
  shown), Reset to Current, Save Scenario (Analyst+;
  name prompt, server snapshot), saved-scenario list
  with status chips and accept/reject (Analyst+).
- Comparison chart: grouped bars baseline vs projected
  spend and projected revenue per channel; tooltips
  format exact decimal strings (T9 rule).
- Money state is integer cents derived from decimal
  strings by string parsing; slider geometry converts
  cents to a number only inside the sanctioned
  conversion helper. No `parseFloat`, no float money
  state. Projection requests debounce 250 ms, carry a
  sequence guard and org-epoch check (T9/T11 patterns),
  and ignore stale responses after org switch/unmount.
- Empty/loading/error states distinguished: no
  connected accounts, accounts but no data, ai-service
  unavailable (503 copy with retry), validation errors
  mapped to fields.

## 9. ai-service wiring and auth (recommended §11.2)

- New module `ai-service/app/simulator.py`: pure
  functions `fit_curves(rows)` and
  `project(curves, allocations, bounds, mode)` plus
  FastAPI routes. No LLM, no MCP client, no shared
  mutable state; concurrent simulations are isolated by
  construction (SEC-12 pattern).
- `numpy` pinned in `requirements.txt`; no scipy.
  OLS is closed-form via numpy least squares on logs;
  the optimizer is the analytic bisection of §4.
- Caller auth: dedicated service token. Api sends
  `X-AdPilot-Service-Token`; ai-service compares in
  constant time against `AI_SERVICE_TOKEN` env,
  fail-fast at startup outside Development when unset,
  never logged or echoed. The token authorizes only
  `/internal/simulations/*`; `/generate` behaviour is
  unchanged in this change. Compose passes the token to
  Api and ai-service only — not Worker, not Mcp, not
  web. `.env.example` documents it.
- Payload caps: fit rows ≤ 90 days × 3 channels,
  project channels ≤ 3, body size bounded, unknown
  fields rejected (pydantic `extra="forbid"`), decimal
  strings parsed with `Decimal` before float conversion
  for logs. Timeouts: Api→ai-service 5s per call with
  cancellation propagation; no retries on project
  (idempotent but user-paced; the next slider move is
  the retry).
- The Api gains an ai-service base URL + service token
  config. It still never holds `Mcp:SigningKey` and
  still never calls `/generate`; T14's boundary is
  narrowed, not broken: Api may call only the simulator
  math endpoints, Worker remains sole report minter and
  sole `/generate` client.

## 10. Acceptance

US-8 adapted to the simulator:

- Given channels with different marginal ROAS, when the
  user applies the optimal split at the current total,
  then budget moves toward the higher-marginal channel
  within recommended bounds, allocations sum to the
  total exactly, and reasons/confidence/warnings are
  shown (FR-7.2).
- Given a saved scenario, when an Analyst rejects it
  and reopens it, then it shows Rejected with decider
  and time, the snapshot is unchanged, and no budget
  anywhere has been applied (FR-7.3).
- Given a Viewer, when they open the simulator, then
  baseline/project work and save/accept/reject are
  hidden and return 403 if called directly.
- Given another tenant's scenario id, then identical
  404; given a body naming another organization, then
  it is rejected as an unknown field and the token's
  tenant wins regardless.

Seeded Org A acceptance (pinned before implementation,
no threshold tuning after):

- Baseline 30d contains exactly Google and Meta (no
  Amazon), both with ≥14 usable days, confidence medium
  or high (never low), exponent clamped ≤ 1, and
  `saturation_not_observed` present — the generator's
  revenue is spend-proportional by construction.
- Optimize at baseline total shifts spend Meta →
  Google (corrected pin, §13.1: fitted marginal ROAS
  is higher on Google), Meta lands at its recommended
  min within one cent (bound-driven optimum on
  near-linear data), Google stays at or below its
  recommended max, and allocations sum to the total
  exactly.
- Custom projection dragging Meta beyond 2× its
  historical max daily spend returns the
  `extrapolation_beyond_2x_historical_max` warning;
  dragging beyond hard max returns 400.
- Sparse control: a channel/window with <14 usable days
  (unit fixture, not seed) returns linear fallback,
  low confidence, and the optimizer does not increase
  its allocation.

Verification split: fit/optimizer/validation/cache/
permission/audit/UI logic is locally testable offline
(pytest, unit tests with fake stores, Vitest/MSW).
RLS on the new table, migration on a fresh database,
real Redis generation invalidation, and compose
Api→ai-service smoke are CI-only and labelled
UNVERIFIED until CI runs them.

## 11. Decisions — RESOLVED 2026-12-21

User approved all seven recommendations as written
("Approve recommendations, implement simulator"):
saved scenario table with accept/reject + audit;
service-token header for ai-service math endpoints;
numpy log-linear OLS + analytic optimizer (no scipy);
`simulations.read` Viewer+ / `simulations.save`
Analyst+; channel-level v1; recommended bounds
50%–150% with hard max 3× warned exploration; T7
generation cache reuse, fail-open.

1. **Scenario persistence** — saved scenarios in a new
   `BudgetSimulationScenario` table with accept/reject
   and audit (satisfies FR-7.3/US-8 decision storage;
   one migration, RLS 15/30) vs stateless v1 (smaller,
   but FR-7.3 deferred and T16 only partly replaced) vs
   decomposing saves into existing
   `BudgetPlan`+`Recommendation` rows (no migration and
   MCP tool lights up, but allocation/confidence/
   warning snapshot has nowhere honest to live and
   impact-per-row allocation is arbitrary).
   *Recommend saved scenario entity; Recommendation
   mapping deferred.*
2. **ai-service caller auth** — dedicated service token
   header for `/internal/simulations/*` (simple,
   constant-time, scoped; one new secret in Api +
   ai-service) vs minted short-lived simulation token
   reusing T12 machinery (Api would need a signing key
   or Worker minting in a synchronous path, and
   ai-service would gain key material it never held) vs
   internal-network trust only (payload carries no
   tenant data, but any compromised container could
   drive the math endpoints and compose currently
   publishes ai-service port 8000).
   *Recommend service token.*
3. **Math stack** — numpy log-linear OLS + analytic
   Lagrange/bisection optimizer (deterministic, exact
   sum invariant, small dependency) vs scipy
   `curve_fit` + SLSQP (heavier image, iterative solver
   nondeterminism at bounds, harder invariants) vs
   hand-rolled stdlib only (no dependency, but
   reimplements least squares the team will extend at
   campaign level).
   *Recommend numpy, no scipy.*
4. **Permissions** — `simulations.read` Viewer+
   (baseline + project what-if) and `simulations.save`
   Analyst+ (save/accept/reject), matching contract
   read/decide roles vs Analyst+ for everything
   (hides a read-only what-if from Viewers who see the
   same numbers) vs Admin+ save (confuses scenario
   decisions with FR-7.1 budget-plan ownership).
   *Recommend Viewer read / Analyst save.*
5. **Granularity** — channel-level v1 (3 sliders,
   dense daily data, defensible curves) vs
   campaign-level now (real decisions live there, but
   per-campaign series are sparse, paused-mix shifts
   dominate, and UI/validation scope multiplies).
   *Recommend channel-level; campaign deferred.*
6. **Bounds** — recommended optimizer/slider bounds
   50%–150% of current daily spend, custom exploration
   to hard max 3× current with extrapolation warnings
   vs unconstrained sliders (optimizer zeroes channels
   on near-linear data; projections extrapolate without
   limit) vs recommended bounds as hard limits (safer,
   but blocks legitimate what-if exploration the
   warnings exist to support).
   *Recommend recommended bounds + warned exploration.*
7. **Curve cache** — reuse T7 generation key
   `v1:sim:{org}:{generation}:{days}:{hash}` with
   15-minute TTL backstop and fail-open refit vs
   independent 1-hour TTL cache (second invalidation
   clock; stale curves after sync) vs no cache (refit
   on every slider projection; wasteful and couples
   slider latency to history size).
   *Recommend T7 generation reuse.*

## 12. Risks / notes

- The Api becomes a synchronous ai-service caller;
  simulator latency now includes Python math (small:
  ≤270 rows, 3 channels) bounded by the 5s timeout.
  Report generation path is untouched.
- numpy adds image size to ai-service; pin it and keep
  scipy out. If campaign-level fitting later needs
  heavier numerics, that change reopens §11.3.
- Saved snapshots embed decimal-string JSON; schema
  evolution is by `ModelVersion` + tolerant readers,
  never by rewriting old snapshots.
- Known-red compose Playwright KPI test (parked
  2026-12-21) remains parked. Simulator compose smoke
  steps are added independently readable; this change
  does not claim CI green while that test is red.
- Archive only after CI green + user review, per
  process; T4–T14 archiving is likewise still pending
  and is not bundled into this change.

## 13. Implementation deviations (2026-12-21)

1. **Seeded acceptance direction corrected (math over
   pin).** §10/spec originally pinned optimize shifting
   Google→Meta with Meta at recommended max. Replicating
   the deterministic generator and fitting the actual
   last-30-day seeded series before writing the fitter
   showed the opposite: Google avg spend 2440.19, ROAS
   3.0304, revenue fit b=1.1101 (clamped to 1,
   marginal ≈3.02); Meta avg 1685.38, ROAS 3.0077,
   b=0.9937→clamped (marginal ≈3.01). Honest marginal
   equalization shifts **Meta→Google**, Meta at its
   recommended minimum. Thresholds were not fudged to
   force the pinned direction; the .NET seeded test, CI
   smoke, and spec scenario assert the corrected
   direction. Confidence medium (clamp cap) and
   `saturation_not_observed` hold as pinned.
2. **InitialCreate RLS amendment.** The initial
   migration's security policy is generated from the
   current model, which now includes
   `BudgetSimulationScenario` — on a fresh database it
   would reference the table before the T16 migration
   creates it, and on an existing database the policy
   would never gain the new predicates. InitialCreate
   now excludes the scenario table from the initial
   policy; the T16 migration adds its FILTER/BLOCK
   predicates after creating the table (Down drops
   predicates first). Already-applied databases are
   unaffected (EF does not re-run applied migrations);
   fresh databases get 15 FILTER / 30 BLOCK. Offline
   script regenerated and grep-verified 15/30.
3. **Save accepts optimize mode without allocations**
   (server recomputes the optimal split for the
   snapshot), mirroring project; custom save requires
   the exact allocation set. Client projections are
   never trusted either way.
