# T3 — Tenant context and isolation plumbing

Status: APPROVED by user 2026-12-20, including all five
recommendations below (dual Membership EF filter; TenantScopedSql
in T3; minimal permission scaffolding in T3; stamp-if-empty /
reject-mismatch SaveChanges; 403 tenant.forbidden for no-org
tokens). Implementation under this change; not archived. Backlog task T3 in
`docs/task-backlog.md`; depends on T1 (schema/RLS built, runtime
unverified pending CI) and T2 (auth implemented, change
`t2-auth-organizations` active/unarchived, tasks 16/18). One change
per task under the OpenSpec discipline (user instruction
2026-12-20).

## Why

T1 built the database barrier (RLS over 14 protected tables) and T2
mints tokens carrying `sub`/`org_id`/`role`, but nothing in the
application layer consumes those claims yet: `AdPilotDbContext` has
no tenant query filter, no connection sets `SESSION_CONTEXT` outside
T2's narrow bootstrap helper, and no endpoint is tenant-scoped.
Every later task (T4 roles/invitations, T5 connectors, T6
ingestion, T7 analytics, T12 MCP tools) assumes shared plumbing
that makes the tenant impossible to forget. T3 is that plumbing,
and the pack flags it (with T12) as carrying the most risk: a leak
here — especially a pooled connection carrying the previous
request's tenant — silently breaks the product's core promise
(NFR-1: isolation outranks every other quality attribute).

## What changes

Per the pack's T3 prompt (`docs/task-backlog.md`), architecture §3
(Tenant context, Data isolation, Authorization), ADR-002/004/005/
009, requirements **NFR-1** and **FR-1.5**:

- `ITenantContext` in Application (organization, user, role),
  populated only from validated JWT claims per request, or set
  explicitly per tenant by background jobs via `ITenantScope`.
  No code path reads a tenant from a body, query string, route or
  header — enforced by architecture tests, not convention.
- EF Core global query filter applied by convention to every
  `ITenantOwned` entity (model-derived, like the RLS table list),
  with Membership dual-predicate bridge semantics.
  `SaveChanges` stamps `OrganizationId` from the context and
  throws on a mismatch (decision 4: stamp-if-empty, reject mismatch).
- A connection interceptor that runs `sp_set_session_context`
  (OrganizationId **and** UserId, read-only) on every opened SQL
  Server connection, so RLS (T1) becomes a live second barrier on
  normal EF paths, not only in T2's bootstrap helper.
- A `TenantScopedSql` helper for Dapper/raw SQL that always adds
  the tenant predicate and parameter (ADR-004), with an
  architecture test failing on Dapper/raw-SQL use outside the
  helper and a small allow-list. (Decision 2: built in T3.)
- A sample tenant endpoint, `GET /api/v1/ad-accounts` (+ detail by
  id), proving the plumbing end to end: only the caller's tenant
  rows, and 404 — never 403 — for another tenant's id
  (api-contract "not found versus forbidden").
- Worker host wired for explicit per-tenant scopes (no job logic
  yet); Mcp host contract documented, wiring deferred to T12.

Spec delta: a **new `tenant-context` capability**
(`specs/tenant-context/spec.md`) rather than extending
`tenancy-rls`. Justification: `tenancy-rls` records the database
barrier as built in T1 (schema, predicates, logins); T3 adds the
application barrier (claims → context → EF filter → session
context). Keeping them separate lets each spec state its own
verification status honestly — the app barrier is largely provable
locally, the DB barrier is still CI-only.

## Scope

In scope: `ITenantContext`/`ITenantScope` and their Api/Worker
wiring; EF global filter + SaveChanges stamping/rejection;
session-context connection interceptor; `TenantScopedSql` helper
and bypass architecture tests; sample ad-accounts list/detail
endpoint with a minimal permission check (boundary below); unit,
SQLite-substitute API, Reqnroll and Testcontainers (CI-only) tests
per design.md; docs/README status updates; a short
"what could still bypass the filter" note (pack deliverable).

Out of scope (later tasks, named so they are not silently
absorbed):

- Invitations, role changes, member management,
  switch-organization, audit-log writes (T4, FR-1.3/1.4/1.6).
- Ad-account creation/connect/sync (T5/T6, FR-2.x/3.x) — the
  sample endpoint is read-only and creates nothing.
- Analytics queries, Redis caching (T7); the Dapper helper, if
  built now, gets no production caller in T3 beyond tests.
- MCP tools and report-token validation (T12, FR-6.x); frontend
  (T8/T9).
- Archiving the T2 change — that still waits on user review / CI.

## Threats to validity / risks

- **SQLite substitute masking session-context bugs.** The
  interceptor, `sp_set_session_context`, pooled-connection reset
  and RLS predicates do not exist in SQLite. Local tests can prove
  the EF filter, stamping, context resolution and endpoint
  behaviour; they prove nothing about the DB barrier. The pack's
  headline acceptance (IgnoreQueryFilters still blocked by RLS;
  pool-size-1 sequential tenants) is CI-only and must stay
  labelled unverified until Testcontainers runs — the failure
  mode is believing isolation is proven because SQLite said so.
- **Pooled-connection context leak.** Session context is
  per-connection and read-only once set; correctness depends on
  the driver resetting pooled connections and on the interceptor
  setting context on *every* open, including the no-tenant case.
  A leak here is cross-tenant data exposure with no error. The
  design sets both keys on every open (null when absent) and the
  CI suite must include the pool-size-1 A-then-B and
  tenant-then-no-tenant sequences.
- **EF filter bypass paths.** `IgnoreQueryFilters`, raw SQL
  (`FromSqlRaw`/`ExecuteSqlRaw`), Dapper, and `Include` graphs
  can all sidestep the global filter; only RLS catches them, and
  only on SQL Server. Mitigation is an allow-list architecture
  scan (initially: no production `IgnoreQueryFilters` at all)
  plus the CI RLS-backstop test — not developer memory.
- **Async context loss / bleed.** An ambient (AsyncLocal) tenant
  scope can be lost across badly-written async boundaries or,
  worse, shared across parallel work for two tenants. Nested
  scopes, disposal clearing, and a ban on parallel multi-tenant
  fan-out over one DbContext must be designed and tested, not
  assumed.
- **Background job forgetting to set context.** A job that queries
  without `ITenantScope.Begin` must fail closed (zero rows /
  throw on write), never fall back to "all tenants". The filter's
  null-tenant semantics decide this; they are pinned by tests.
- **Read-only session context vs bootstrap writes.** T2's
  bootstrap helper uses dedicated connections precisely to avoid
  read-only/pool interplay. Generalising it carelessly in T3 could
  break login/org-creation under real RLS in ways local tests
  cannot see. The design keeps the narrow helper (see design §5)
  rather than refactoring a working auth path in the same change
  that adds the interceptor.

## Acceptance criteria

Pack T3 acceptance, restated measurably (full scenarios in
`specs/tenant-context/spec.md`):

1. Org A and Org B each have ad accounts; an Org A token calling
   `GET /api/v1/ad-accounts` receives only A accounts (SQLite API
   test locally; Testcontainers in CI).
2. An Org A token requesting an Org B ad-account id receives 404
   with problem details, revealing nothing about B.
3. A query using `IgnoreQueryFilters` in Org A context still
   returns no Org B rows because of RLS (CI-only; unverified
   locally, labelled as such).
4. With connection pool size 1, sequential requests for Org A then
   Org B each see only their own data, and a following no-tenant
   request sees zero tenant rows (CI-only).
5. A job scope for Org A, once disposed, leaves the context
   cleared and a subsequent tenant query returns no rows.
6. Dapper/raw SQL outside `TenantScopedSql` (and the named
   allow-list) fails an architecture test, proven capable of
   failing on a synthetic violation.
7. No tenant value is accepted from body/query/route/header:
   sending another org's id in each position to the sample
   endpoint changes nothing (API test), and request DTOs carrying
   a tenant field fail an architecture scan.
8. Build 0 warnings/errors; unit + Reqnroll + SQLite API suites
   green locally with exact counts; integration scenarios written
   and skipping-with-reason locally / running in CI;
   `openspec validate --all` passes (expect 4); honest unverified
   list in the completion report.

Forbidden, whatever the test pressure: weakening or disabling RLS
predicates; `IgnoreQueryFilters` in production code outside the
allow-list; reading tenant identity from client input; presenting
SQLite results as RLS/session-context proof; lowering any
acceptance bar above to make a run pass.

## Decisions (resolved 2026-12-20: user approved every recommendation)

1. **Membership EF filter semantics.** (a) Mirror RLS dual
   predicate: `OrganizationId = ctx org OR UserId = ctx user`
   *(recommended — app and DB barriers agree; login/`/me` own-
   membership reads work through the filter; union semantics
   pinned by tests)*; (b) org-only filter + narrow
   `IgnoreQueryFilters` bootstrap (breaks the zero-production-
   ignore rule on day one); (c) no Membership filter, rely on RLS
   + explicit `Where` (weakest app barrier on the most sensitive
   table). Detail: design §3.
2. **`TenantScopedSql` Dapper helper now vs T7.** (a) Build the
   minimal helper + bypass scan in T3 as the pack specifies
   *(recommended — the guard exists before the first analytics
   query is written; cost is one pinned package and a small
   helper with test-only callers)*; (b) defer to T7 with an
   interim "no raw SQL/Dapper at all" scan (less unused code,
   but deviates from pack acceptance and ADR-004's helper-first
   rule). Detail: design §6.
3. **Permission policies in T3 vs T4.** (a) Minimal scaffolding
   in T3: permission constants, role→permission map, policy
   handler, sample endpoint declares `adaccounts.read`
   (Viewer+); T4 adds member/invitation/switch permissions
   *(recommended — FR-1.5 is cited by T3 and the sample endpoint
   needs a real check; scope stays precise)*; (b) defer all
   policies to T4, sample endpoint checks only "has org"
   (FR-1.5 then starts in T4 despite the pack citing it here).
   Detail: design §7.
4. **SaveChanges stamping strictness.** (a) Stamp when
   `OrganizationId` is empty, throw when preset-and-different,
   throw on any tenant write with no org context, forbid changing
   `OrganizationId` on update *(recommended — exactly the pack's
   "stamps and throws if different", fail-closed)*; (b) throw on
   any preset value even if matching (stricter, but fights
   legitimate explicit construction in jobs/tests); (c) always
   overwrite with context (rejected in design — silently masks
   cross-tenant bugs instead of surfacing them). Detail:
   design §4.
5. **No-org token on a tenant endpoint: 401 vs 403.** The pack's
   T3 prompt says tenant endpoints return 401 when `org_id` is
   missing; the api-contract reserves 401 for unauthenticated and
   403 for forbidden, and T2's design said T3 must treat missing
   `org_id` as forbidden. (a) 403 `tenant.forbidden`
   *(recommended — the token is valid, the caller simply has no
   tenant yet; matches contract + architecture §3 error example)*;
   (b) 401 per the pack prompt literally. This is a docs
   contradiction surfaced, not silently resolved. Detail:
   design §7.
