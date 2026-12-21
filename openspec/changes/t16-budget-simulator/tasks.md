# T16 tasks — Budget Reallocation Simulator

## 1. Decisions and groundwork
- [x] 1.1 Record design §11 decisions RESOLVED on
      approval (persistence, ai-service auth, math
      stack, permissions, granularity, bounds, cache)
- [x] 1.2 Permissions `simulations.read` Viewer+ /
      `simulations.save` Analyst+ in matrix + nav item;
      matrix tests; ungated-endpoint scan covers new
      actions

## 2. Persistence (if §11.1 saved scenarios approved)
- [x] 2.1 `BudgetSimulationScenario` entity + status
      enum + configuration (composite tenant keys,
      checks, indexes); migration; offline script
      regenerated; RLS verified 15 FILTER / 30 BLOCK
- [x] 2.2 Audit actions `simulation.scenario_saved/
      accepted/rejected` through `IAuditWriter`,
      same-transaction fail-closed

## 3. Historical data and cache (.NET)
- [x] 3.1 Daily channel aggregation store via
      `TenantScopedSql` (reporting-currency sums,
      connected-channel zero-fill, freshness)
- [x] 3.2 Baseline facts in decimal: current daily
      averages, ROAS, historical max, coverage,
      recommended/hard bounds
- [x] 3.3 Curve cache `v1:sim:{org}:{generation}:
      {days}:{hash}` reusing T7 generation, 15-min TTL,
      fail-open refit; key org-scoping tests

## 4. ai-service math (Python)
- [x] 4.1 `simulator.py` fit: log-linear OLS (numpy
      pinned), sparse linear fallback (<14 usable days
      or low spend variance), one-pass 3σ outlier
      exclusion, exponent clamp/fallback rules,
      confidence grading
- [x] 4.2 Project: power/linear projection, marginal
      ROAS, impact range, reasons, warnings vocabulary
- [x] 4.3 Analytic bounded optimizer (bisection on
      marginal ROAS, bang-bang linear channels,
      deterministic tie-break, cent-exact sum,
      infeasible-bounds error, low-confidence channels
      never increased)
- [x] 4.4 Internal endpoints `/internal/simulations/
      fit|project`: service-token auth (constant-time,
      fail-fast config), payload caps, unknown fields
      rejected, decimal-string boundary, token never
      logged/echoed

## 5. Simulator API (.NET)
- [x] 5.1 `GET /simulations/baseline` (days whitelist,
      cache/fit orchestration, freshness outside cache,
      503 `simulation.unavailable` when ai-service down
      and cache cold)
- [x] 5.2 `POST /simulations/project` custom/optimize
      with full bounds/sum/channel-set validation,
      decimal-string parsing, no server-side clamping,
      no audit row
- [x] 5.3 Scenario save/list/detail/accept/reject:
      server recomputes at save, immutable snapshot,
      cross-tenant identical 404, no-org 403, decision
      state machine + idempotent repeats + 409 on
      opposite decision
- [x] 5.4 Api ai-service client (base URL + service
      token config, 5s timeout, cancellation, problem
      mapping); Api still holds no `Mcp:SigningKey`

## 6. Simulator UI (web)
- [x] 6.1 `/simulator` view: window selector (URL
      state), KPI baseline-vs-projected strip with
      impact range, stale banner, empty/error states
- [x] 6.2 Channel sliders + numeric inputs in integer
      cents, total lock + allow-total-change toggle,
      marginal/confidence/warning badges, no-data
      channel disabled
- [x] 6.3 Debounced (250 ms) projection with sequence
      + org-epoch guards; Apply Optimal Split; Reset
      to Current; comparison chart with exact-string
      tooltips
- [x] 6.4 Save scenario + list + accept/reject gated
      on `simulations.save`; Viewer sees read-only
      simulator
- [x] 6.5 Vitest: slider total invariant, debounce/
      stale-response handling, warning/confidence
      rendering, permission gating, decimal-string
      formatting (no float money)

## 7. Tests
- [x] 7.1 pytest: fit recovery on known power curves,
      sparse fallback, outlier exclusion, exponent
      clamp, optimizer sum/bounds invariants, linear
      bang-bang, infeasible bounds, low-confidence
      no-growth, service-token auth, payload caps
- [x] 7.2 Unit: baseline aggregation/bounds, cache key
      org-scoping + generation invalidation, project
      validation matrix, scenario snapshot immutability,
      decision state machine, audit fail-closed,
      permission matrix cells
- [x] 7.3 BDD US-8 simulator scenarios: optimal split
      moves budget within bounds, rejected scenario
      stored with decider, Viewer cannot save, tenant
      field in body rejected
- [x] 7.4 Seeded Org A acceptance (design §10):
      Google+Meta only, confidence never low,
      saturation warning, optimize shifts Google→Meta
      to recommended max, exact total, extrapolation
      warning and hard-max 400
- [x] 7.5 Integration (Testcontainers, CI-only): RLS
      invisibility on scenario table, migration on
      fresh database, real Redis generation
      invalidation of simulator curves

## 8. Wiring and verification
- [x] 8.1 Compose: Api ai-service URL + service token
      passthrough (Api + ai-service only);
      `.env.example`; README status/roadmap and
      api-contract simulator endpoints
- [x] 8.2 CI compose-smoke simulator flow (seeded Org A
      baseline → optimize → save → reject) and
      Playwright slider/optimal-split flow, steps
      independently readable while KPI test is parked
- [x] 8.3 Full receipts: build, exact .NET/pytest/
      Vitest counts, lint/typecheck/build,
      `openspec validate --all`; honest UNVERIFIED list
- [ ] 8.4 Archive only after CI green + user review
