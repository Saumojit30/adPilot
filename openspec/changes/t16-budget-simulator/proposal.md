# T16 — Budget Reallocation Simulator

Status: APPROVED + IMPLEMENTED 2026-12-21 (all 7
recommendations approved; see design §11 RESOLVED
and §13 deviations). Unarchived pending CI green +
user review. This change
replaces the original T16 rule-based budget
recommendations in `docs/task-backlog.md` (depends on
T7; FR-7.1 to FR-7.3; US-8). T0–T14 core is complete;
T15 ELK remains optional and unrelated.

## Why

AdPilot can now show what happened (T7/T9), alert when
performance breaks (T10/T11), and explain it in cited
reports (T12–T14). It cannot yet answer the next
decision question: **what should happen if daily budget
moves between Google, Meta, and Amazon?**

The original T16 design was a nightly rule-based
optimizer writing static `Recommendation` rows. An
interactive simulator is a better product surface and a
better demonstration: the user sees the current split,
drags channel sliders under a total-budget constraint,
compares baseline versus projected revenue,
conversions, blended ROAS, and marginal return, can ask
for the bounded optimal split, and can save the scenario
with an accept/reject decision. Nothing is applied to
an ad platform automatically (FR-7.3).

The responsibility split follows the existing
architecture exactly:

- **.NET Api/Application/Infrastructure** owns tenant
  identity, permissions, RLS-scoped historical reads,
  bounds validation, Redis curve caching, scenario
  persistence, and audit.
- **Python ai-service** owns only stateless curve
  fitting and projection/optimization math over rows or
  fitted parameters supplied by .NET. It never touches
  SQL Server and receives no tenant identifier.
- **Vue** owns sliders, debounced projection calls,
  comparison cards/chart, confidence and warning
  display, and saved-scenario affordances.

Facts verified in-repo that shape the scope:

- **T16 ground exists but is unused**: `BudgetPlan`,
  `BudgetChannelLimit`, and `Recommendation` entities
  are tenant-owned and RLS-protected (T1); the MCP
  `get_budget_recommendations` tool reads
  `Recommendation` rows (T12), but nothing writes them.
  `docs/api-contract.md` pins `GET/PUT
  /budgets/current` (Admin), `GET /recommendations`
  (Viewer), and accept/reject (Analyst), none of which
  is implemented.
- **Analytics data is ready**: `SqlAnalyticsStore`
  aggregates reporting-currency spend/revenue as
  `Σ(original × stamped FxRate)` through
  `TenantScopedSql`, with EF filtering and SQL Server
  RLS as barriers. The simulator needs the same sums
  grouped by channel and day; no new ingestion or FX
  rule is required.
- **Money discipline is already fixed**: public money,
  conversions, and ratios are decimal strings (T7);
  Vue has a branded `DecimalString` type and bans float
  conversion outside sanctioned chart geometry (T9).
  Simulator requests, responses, cache payloads, and
  internal ai-service payloads must preserve that rule.
  JSON numbers such as `1000.00` are forbidden for
  money.
- **Cache invalidation is already solved**: T7 uses
  per-organization generation keys
  (`v1:analytics:{orgId}:gen`); sync/connect/disconnect
  increments the generation and orphans prior entries
  to TTL expiry, with fail-open Redis behaviour. The
  simulator reuses that generation rather than inventing
  a second invalidation clock.
- **ai-service caller auth is an open seam**: T13's
  `/generate` trusts the report token only as a bearer
  credential to forward to MCP; it does not authenticate
  its caller. T14 deliberately keeps the Api from
  calling ai-service and from holding `Mcp:SigningKey`;
  the Worker is sole minter and sole ai-service client.
  A synchronous simulator makes the Api a second
  ai-service caller, so caller authentication is an
  explicit decision (design §11.2), not an assumption.
- **Permissions**: `recommendations.read` exists
  (Analyst+, for the MCP tool), but no
  `simulations.*` permission exists and the web nav has
  no simulator item. Contract roles for the old surface
  are read Viewer / decide Analyst / budget-plan Admin.
- **Seeded data is near-linear by construction**: the
  deterministic generator derives revenue as spend × a
  fixed campaign ROAS, with weekend/trend/noise factors
  and three pinned anomaly days. Channel revenue is
  therefore almost proportional to channel spend; fitted
  exponents will land near 1 (little observed
  saturation), and an unconstrained optimizer would push
  budget to a bound. Bounds, confidence, and warnings
  are therefore part of correctness, not decoration.
  Seeded Org A has Google + Meta only (Amazon is in
  Org B), so acceptance must not invent a third channel.

## What changes

- **Simulator API** under `/api/v1/simulations`:
  - `GET /baseline?days=30|60|90` — current daily
    average spend/revenue/conversions/ROAS per
    connected channel, recommended bounds, historical
    maximum, data coverage, fitted-model summary,
    confidence, and warnings.
  - `POST /project` — `mode:"custom"` projections for
    user allocations or `mode:"optimize"` for the
    bounded optimal split at the same total daily
    budget. Response carries baseline, projected,
    delta, expected-impact range, per-channel marginal
    ROAS, confidence, reasons, and warnings.
  - Saved scenarios (recommended, design §11.1):
    `POST /scenarios`, `GET /scenarios`,
    `GET /scenarios/{id}`, and accept/reject decision
    endpoints. The server recomputes the projection at
    save time; client-supplied projected figures are
    never trusted or stored.
- **Historical read model**: one tenant-scoped daily
  channel aggregation (date, channel, reporting spend,
  reporting revenue, conversions) over the selected
  window ending yesterday UTC, including connected
  channels with no rows as explicit no-data channels.
- **Curve cache**: fitted curves and baseline facts in
  Redis under
  `v1:sim:{orgId}:{generation}:{days}:{hash}` where the
  hash covers resolved range and model version. The
  generation is T7's per-org generation, so a successful
  sync invalidates simulator curves with analytics.
  Redis failure fails open to refitting.
- **ai-service math endpoints**: internal
  `POST /internal/simulations/fit` and
  `POST /internal/simulations/project`. Power curve
  `R(s) = a·s^b` per channel for revenue and
  conversions, log-linear OLS fitting, sparse-data
  linear fallback, analytic bounded optimizer,
  marginal-return and impact-range calculation. No
  database access, no tenant field, no LLM.
- **Persistence** (recommended): one
  `BudgetSimulationScenario` tenant-owned table storing
  the immutable allocation/baseline/projection/warning
  snapshot, model version, status
  Saved/Accepted/Rejected, saver and decider. One
  migration; RLS grows from 14 FILTER / 28 BLOCK to
  15 / 30 and is verified as such. Audit
  `simulation.scenario_saved`,
  `simulation.scenario_accepted`, and
  `simulation.scenario_rejected` in the same transaction
  as the mutation. Slider projections write no audit
  rows.
- **Simulator UI** at `/simulator`: window selector,
  baseline-versus-projected KPI cards, per-channel
  sliders and numeric inputs locked to total budget
  (with an explicit allow-total-change toggle),
  marginal-return and confidence badges, warnings,
  baseline/projected comparison chart, Apply Optimal
  Split, Reset to Current, and saved-scenario
  save/list/accept/reject affordances gated by
  permission. Projection calls debounce at ~250 ms with
  stale-response guards.
- **Verification**: Python fit/optimizer invariants,
  .NET validation/cache/permission/audit tests, Vue
  slider/debounce/warning tests, BDD US-8 scenarios
  adapted to the simulator, seeded Org A acceptance,
  and compose smoke through Api → ai-service with the
  real stack. CI-only items are labelled unverified
  until CI runs them; the parked compose Playwright KPI
  failure is not claimed fixed by this change.

## Scope out

- Campaign-level simulation (channel-level v1;
  campaign curves are sparser and are a later change).
- Applying budgets to Google/Meta/Amazon, or any
  write path to a channel connector. Accepting a
  scenario records a decision only (FR-7.3).
- Nightly/static recommendation generation and pacing
  alerts (FR-7.4). The existing `Recommendation` table
  and MCP tool remain as-is; mapping saved/accepted
  scenarios into `Recommendation` rows is deferred
  unless design §11.1 chooses that persistence instead.
- `GET/PUT /budgets/current` budget-plan management
  (FR-7.1 as a standing plan). Simulator total and
  bounds are per-scenario inputs, not a saved plan.
- Learned/black-box ML, cross-channel interaction
  effects, seasonality decomposition, and causal uplift
  claims. The curve is an explicit, inspectable
  diminishing-returns approximation.
- T15 ELK, archiving earlier changes, and fixing the
  parked CI KPI test.

## Forbidden shortcuts

- ai-service database access, database credentials, or
  a tenant/organization field in any simulator payload.
  Tenant comes only from the verified JWT in .NET.
- Float money anywhere: request, response, cache,
  internal payload, saved snapshot, or Vue state.
  Decimal strings at every boundary; float exists only
  inside Python curve math and sanctioned slider/chart
  geometry, never as stored or transmitted money.
- A projection without per-channel confidence and a
  warnings array, or presenting projected figures as
  guarantees. Sparse, extrapolated, stale, or
  near-linear fits must say so.
- Silent clamping of invalid allocations. The UI may
  clamp slider movement; the API rejects negative,
  duplicate, missing, out-of-hard-bound, or
  sum-mismatched allocations with field errors.
- Audit rows per slider drag or projection call; audit
  is for saved scenarios and decisions only.
- Trusting client-computed projections at save time, or
  mutating a saved snapshot after creation. Decisions
  change status/decider only.
- Weakening T3/T7/T12/T13 gates (tenant barriers,
  cache key org-scoping, token boundaries, validator)
  to make the simulator pass.

## Threats to validity / risks

- **Observational, not causal**: daily spend variation
  is driven by weekends, pacing, anomalies, and
  platform delivery, not randomized budget experiments.
  A fitted curve describes association in the window;
  moving budget may not reproduce the projection. UI
  copy and warnings must keep that honest.
- **Near-linear seeded data**: with exponent near 1,
  the optimizer is bound-driven. That is correct given
  the data, but acceptance pins the behaviour so bounds
  are not tuned after the fact to manufacture a nicer
  answer.
- **Anomaly contamination**: seeded spike/drop days and
  real incidents can distort OLS. The design includes a
  bounded one-pass residual exclusion with the excluded
  count reported, rather than silent data cleaning.
- **Mix shift**: channel curves aggregate campaigns;
  pausing or launching campaigns inside the window
  changes the mix the curve describes. Coverage and
  confidence signals mitigate, not eliminate, this.
- **Synchronous dependency**: baseline/project now
  depend on ai-service availability in the request path.
  Cache hits soften baseline; project returns a clear
  503 problem when ai-service is unavailable rather than
  fabricating numbers in .NET.
