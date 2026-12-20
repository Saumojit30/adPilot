# T3 tasks — tenant context and isolation plumbing

Approved 2026-12-20 with all five recommendations (dual
Membership filter, TenantScopedSql now, minimal permission
scaffolding, stamp-if-empty/reject-mismatch, 403
tenant.forbidden for no-org token). Tests first
where practical; each step independently verifiable. No step
claims SQL Server/RLS verification locally — that is CI-only
(design.md §11). Forbidden throughout: weakening RLS, production
`IgnoreQueryFilters` outside the allow-list, tenant identity from
client input, presenting SQLite results as RLS proof.

## 1. Test scaffolding and guards first

- [x] 1.1 Architecture scans with synthetic-violation proofs:
      tenant-from-client (request DTOs, query/header binding),
      `IgnoreQueryFilters` (empty production allow-list),
      Dapper/raw-SQL/`SqlCommand` allow-list (bootstrap helper,
      health checks, migration RLS SQL), `org_id` claim reads
      confined to tenant middleware + token minting.
- [x] 1.2 Reqnroll tenant-isolation feature wired to the SQLite
      substitute host (scenarios from
      `specs/tenant-context/spec.md`); fails for the right reason
      (404/501) before implementation. Substitute named honestly:
      app-layer proof only, not RLS.

## 2. Tenant context and scope (Application)

- [x] 2.1 `ITenantContext` / `ITenantScope` interfaces +
      AsyncLocal ambient implementation; `TenantContextMissing`
      and `TenantMismatch` exceptions with stable codes.
- [x] 2.2 Unit tests: empty context fail-closed, nesting +
      disposal restore, outermost dispose clears, async flow into
      awaited children, parallel branches with different orgs do
      not bleed.
- [x] 2.3 Api tenant middleware after authentication: claims
      `sub`/`org_id`/`role` → ambient scope per request;
      unparseable org/role fails closed to no-tenant; anonymous
      endpoints get empty scope. Retire tenant reads from T2's
      `Caller` helper.
- [x] 2.4 Worker registration (persistence + tenant services,
      heartbeat unchanged) + unit test of the per-org job shape:
      fresh DI scope, `BeginOrganization`, query, dispose, next
      org sees only its rows. Mcp host untouched (T12 contract
      documented in design §10 only).

## 3. EF global filter and SaveChanges rules

- [x] 3.1 DbContext takes `ITenantContext` via DI; design-time
      factory uses empty context; model building independent of
      current tenant values (filter parameterised, pinned by
      test).
- [x] 3.2 Global query filter by convention over `ITenantOwned`
      (model-derived); Membership per decision 1 (dual predicate
      recommended). Model test: filtered set == RLS protected set
      (13 org-only + Membership).
- [x] 3.3 SaveChanges stamping/rejection per decision 4:
      stamp-if-empty, preset-mismatch throws, no-context tenant
      write throws, OrganizationId move on update throws,
      delete mismatch throws, Membership write under user-only
      scope throws. Unit tests for the full matrix (SQLite).
- [x] 3.4 SQLite tests: org-only entities invisible across
      tenants and with no context; Membership union semantics
      (org context, user context, both, neither) pinned exactly
      as RLS would behave, labelled app-layer only.

## 4. Session-context interceptor

- [x] 4.1 Extract shared `SessionContextSetter` (both keys,
      read-only, NULL when absent) used by the interceptor and
      T2's bootstrap helper; bootstrap behaviour unchanged,
      callers untouched.
- [x] 4.2 `DbConnectionInterceptor` on the app DbContext: sets
      OrganizationId + UserId on every opened SQL Server
      connection; no-ops on SQLite. Ordering rule documented in
      code: scope before first connection open; tenant switch =
      new DI scope/DbContext.
- [x] 4.3 Confirm migrator/health-check connections acquire no
      tenant context; Api still starts with database absent
      (health live 200 / ready 503 preserved).

## 5. TenantScopedSql helper (per decision 2)

- [x] 5.1 If approved now: pin Dapper centrally (Infrastructure
      only); helper requires tenant context + `@OrganizationId`
      predicate token, rejects caller-supplied OrganizationId
      parameter, injects it from context, runs over the EF
      connection so the interceptor applies. Unit tests for every
      rejection rule. No production caller in T3.
- [x] 5.2 N/A — decision 2 resolved as build-now (5.1), so this
      deferred-branch task does not apply; ticked as N/A at archive
      time (2026-12-20), not as work performed. If deferred to T7 instead: interim no-raw-SQL scan with
      empty helper allow-list, and proposal/design updated to
      record the pack-acceptance deviation explicitly.

## 6. Permission scaffolding and sample endpoint (per decisions 3, 5)

- [x] 6.1 If approved: permission constants, role→permission map,
      policy handler reading role from `ITenantContext`;
      `adaccounts.read` = Viewer+. Controllers declare permission,
      never role. T2 endpoints keep current authorize semantics.
- [x] 6.2 `GET /api/v1/ad-accounts` + `GET /api/v1/ad-accounts/{id}`
      via Application use case + store; credential never in DTO;
      cross-tenant/nonexistent id → identical 404 problem
      details; no-org token → status/code per decision 5.
- [x] 6.3 SQLite API tests: list isolation A vs B, detail 404
      equivalence, no-org behaviour, client-supplied org id in
      query/body/header ignored, unauthenticated → 401.

## 7. CI-only integration tests (written now, run in CI)

- [x] 7.1 Testcontainers: `IgnoreQueryFilters` in Org A context
      returns no Org B rows (RLS backstop).
- [x] 7.2 Testcontainers: pool size 1 sequential Org A → Org B →
      no-tenant; only own / zero rows each time; Membership
      UserId context does not leak across requests.
- [x] 7.3 Testcontainers: interceptor session-context readback
      (both keys, read-only enforced); TenantScopedSql real query
      tenant-only (if built in 5.1); raw cross-tenant write
      blocked by BLOCK predicate.
- [x] 7.4 Testcontainers regression: T2 bootstrap paths (login
      membership read, create-org write) still pass with the
      interceptor registered. All skip with DockerUnavailable
      reason locally; do not claim they pass.

## 8. Verification and close-out

- [x] 8.1 Local: build 0 warnings/errors; unit + Reqnroll +
      SQLite API suites green with exact counts; architecture
      scans proven capable of failing.
- [x] 8.2 Live Api smoke: health live/ready preserved,
      unauthenticated sample endpoint → 401 problem details with
      correlation ID; no tenant/user secrets in logs. Stop
      server, ports free. (Full DB flow remains CI/user-machine.)
- [x] 8.3 "What could still bypass the filter" note finalised
      (design §9) into README/docs; README status updated;
      `openspec validate --all` passes.
- [x] 8.4 Archive change and fold tenant-context delta into
      `openspec/specs/tenant-context/` only when acceptance
      criteria are met, with CI-only items explicitly listed as
      unverified in the completion report. Do not archive T2 as
      part of this change. (Left open deliberately until CI/user
      review; section 7 tasks were ticked as *written*, skipping
      locally with DockerUnavailable reason. COMPLETED 2026-12-20:
      GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20) — both jobs success, including the Testcontainers
      integration step (IgnoreQueryFilters backstop, pool-size-1
      leak, interceptor readback) and compose-smoke readiness;
      user approved archiving T2 and T3; this change archived and
      tenant-context delta folded into
      `openspec/specs/tenant-context/`. Exact CI test counts not
      readable (logs need auth), none claimed.)
