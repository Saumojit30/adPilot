# T3 design — tenant context and isolation plumbing

Source of truth: `docs/task-backlog.md` T3 prompt,
`docs/architecture.md` §3 + ADR-002/004/005/009,
`docs/data-model.md` Row-level security, `docs/prd.md` NFR-1 /
FR-1.5, `docs/api-contract.md` (status codes, ad-accounts
catalogue). Grounded in current code at HEAD `041bd2e`:
`AdPilotDbContext` has no filter/interceptor yet and takes only
`DbContextOptions`; claims are minted as `sub`/`org_id`/`role`
(`JwtTokenService`, `MapInboundClaims = false`); the only session
context in the codebase is T2's `MembershipBootstrapQueries`
(dedicated `SqlConnection`, read-only context, raw SQL); Worker
and Mcp are minimal hosts with no persistence registration; no
Dapper package is referenced anywhere yet.

## 1. ITenantContext and ITenantScope (Application)

Interfaces in Application (architecture §2: Application owns
interfaces, knows nothing of HTTP/SQL):

```csharp
public interface ITenantContext
{
    Guid? OrganizationId { get; }   // null = no active tenant
    Guid? UserId { get; }           // null = anonymous / job
    Role? Role { get; }             // null when no org (T2 rule)
    bool HasTenant => OrganizationId is not null;
    Guid RequireOrganizationId();   // throws TenantContextMissing
}

public interface ITenantScope
{
    IDisposable BeginOrganization(Guid organizationId,
        Guid? userId = null, Role? role = null);
    IDisposable BeginUser(Guid userId); // bootstrap reads (ADR-009)
}
```

One ambient implementation backed by `AsyncLocal<TenantState?>`
lives in Application (BCL only — no HTTP, no EF). It is registered
as a singleton accessor; `ITenantContext` reads the current
ambient state. Rules:

- **Api:** middleware placed after `UseAuthentication()` reads the
  validated `ClaimsPrincipal` — `sub` → UserId, `org_id` →
  OrganizationId, `role` → Role (parsed to the Domain enum;
  unparseable role or org_id fails closed: treated as no tenant,
  never guessed) — and begins an ambient scope for the request,
  disposing it at request end. Anonymous endpoints (register/
  login/refresh/health) get an empty scope. Controllers and use
  cases never read claims directly for tenant identity after T3
  (T2's `Caller` helper is retired or reduced to non-tenant use).
- **Worker/jobs:** `using (scope.BeginOrganization(orgId))` per
  tenant processed, inside a fresh DI scope per iteration so the
  DbContext and its connection are born inside the tenant scope
  (see §5 ordering rule). Disposal restores the previous state
  (nesting supported and tested); after the outermost dispose the
  context is empty — pack acceptance 5.
- **Bootstrap:** `BeginUser(userId)` exists for ADR-009 reads;
  in T3 its production caller is none (T2's helper stays, §5) —
  it is specified now so T4 invitation-accept has the primitive
  and tests can pin semantics.
- **No client input:** nothing in Api/Application binds
  OrganizationId/TenantId from body, query, route or header.
  Resource ids in routes (e.g. `/ad-accounts/{id}`) are not tenant
  ids; the lookup runs under the caller's filter and 404s across
  tenants. Guard strategy in §8.
- **Async discipline:** AsyncLocal flows into awaited children;
  mutations inside a child do not flow back up, which is why
  `Begin*` returns a disposable the *owning* flow must dispose.
  Parallel fan-out over multiple tenants in one flow, and sharing
  one DbContext across tenants, are forbidden patterns — stated
  here, and the scope tests include a parallel-isolation case
  (two `Task.Run` branches, different orgs, no bleed).

## 2. Where the context is consumed

Three consumers, all reading the same ambient state so they can
never disagree: the EF global filter (§3), SaveChanges stamping
(§4), and the session-context interceptor (§5). The DbContext
receives `ITenantContext` via DI (`AddDbContext` with a service
provider factory); the design-time factory and migration path
construct it with an empty context, which is safe because
migrations run as the migrator login and model building must not
depend on a tenant. Model building uses the context *type*, not
its current values: filter expressions reference a DbContext
member (`CurrentOrganizationId` / `CurrentUserId` properties
delegating to `ITenantContext`) so EF parameterises the value per
query instead of baking in the value at model-build time. A unit
test pins this (same context type, two ambient states, different
generated SQL parameters / SQLite results) because capturing a
constant here is the classic silent-failure mode.

## 3. EF Core global query filter — decision 1 (RESOLVED: (a) dual predicate)

Applied by convention in `OnModelCreating`: iterate model entity
types, and for each CLR type implementing `ITenantOwned` attach a
filter built from the marker — model-derived exactly like the RLS
table list in `TenantRlsSql`, never a hand-maintained list. A
model test asserts the filtered set equals the RLS protected set
(13 org-only + Membership), so a new tenant entity cannot gain
one barrier and miss the other.

- **Org-only entities (13):**
  `e.OrganizationId == CurrentOrganizationId`. With no org
  context the comparison is against NULL and returns zero rows —
  fail-closed for forgotten job scopes and anonymous paths, no
  special-casing.
- **Membership (bridge) — decision 1.** Options:
  (a) *Mirror RLS dual predicate (recommended):*
  `e.OrganizationId == CurrentOrganizationId ||
   e.UserId == CurrentUserId`. App and DB barriers then have
  identical semantics: login/`/me` own-membership reads, member
  lists inside an org, and the both-contexts union all behave
  the same at both layers, and no `IgnoreQueryFilters` is needed
  anywhere in production. Cost, stated plainly: the union means
  a bare `db.Memberships` query in Org A also returns the
  caller's own Org B row — the filter is a barrier, not a query;
  use cases that mean "members of this org" (T4) must still write
  the explicit org predicate, and a test pins the union so nobody
  mistakes the filter for that predicate.
  (b) Org-only filter; bootstrap reads use a narrow
  `IgnoreQueryFilters` wrapper. Simpler filter, but introduces
  the first production ignore on day one and makes app/DB
  semantics differ exactly where ADR-009 made them subtle.
  (c) No Membership filter; rely on RLS + explicit `Where`.
  Rejected as a recommendation: weakest app barrier on the table
  holding roles, and SQLite tests would prove nothing about it.
- **Non-tenant entities** (Organization, AppUser, RefreshToken):
  no filter. Organization reads by id are therefore *not*
  tenant-scoped by the filter — use cases must only ever load the
  caller's organization via context id (T4 member/org endpoints
  inherit this rule; noted in the bypass note, §9).
- **Include graphs:** EF applies filters to included tenant
  entities; a cross-tenant navigation simply materialises empty.
  No `Include` of tenant collections exists yet; the rule is
  recorded so T5+ does not rediscover it.

`IgnoreQueryFilters` discipline: **zero production call sites in
T3.** An architecture scan (§8) fails on any occurrence in `src/`
outside an explicit allow-list (initially empty). Future use
requires a named wrapper, a spec/ADR update, and RLS as the
remaining barrier — the CI backstop test (acceptance 3) uses it
in test code only to prove that barrier exists.

## 4. SaveChanges stamping and write rejection — decision 4 (RESOLVED: (a) stamp-if-empty + reject-mismatch)

Implemented as a `SaveChangesInterceptor` (or DbContext override —
implementation detail; behaviour is what's specified) inspecting
change-tracker entries for `ITenantOwned` entities:

- **Added:** if `OrganizationId == Guid.Empty`, stamp from
  context; if preset and equal to context, accept; if preset and
  different, throw `TenantMismatchException` before any SQL runs.
  With no org context, any tenant-entity insert throws — there is
  no anonymous/system write path in T3; jobs and bootstrap writes
  establish a scope first (org creation already does via T2's
  helper; future seeders use `BeginOrganization` per org).
- **Modified:** changing `OrganizationId` (original ≠ current)
  always throws, even to the context org — rows do not move
  tenants. Modifying a row whose `OrganizationId` ≠ context org
  throws (defence against tracked-entity writes the filter never
  saw).
- **Deleted:** same mismatch rule as Modified.
- **Membership writes** require an org context specifically: a
  user-only scope (`BeginUser`) cannot insert/update/delete a
  membership through EF, mirroring the org-only BLOCK predicate
  (ADR-009). The EF layer must not offer a write path the DB
  would reject.
- Decision 4 options: (a) stamp-if-empty + reject-mismatch
  *(recommended — the pack's exact wording, fail-closed, still
  allows explicit construction in jobs/tests when it matches)*;
  (b) reject any preset value (stricter; fights legitimate
  explicit construction and T5 connector upserts that build rows
  for a known account's org); (c) always overwrite from context
  (rejected: silently "fixes" cross-tenant bugs into wrong-tenant
  writes instead of surfacing them — a protection removed, not a
  convenience).
- The exception maps to a 500-class problem detail with a stable
  code if it ever escapes a use case (it indicates a bug, not a
  client error); it is logged with tenant/user/correlation ids,
  never with entity payloads. RLS BLOCK predicates remain the DB
  backstop for anything that bypasses EF entirely (CI-proven).

## 5. Session-context connection interceptor and the T2 bootstrap helper

`DbConnectionInterceptor` in Infrastructure, registered on the
DbContext options:

- On `ConnectionOpened`/`ConnectionOpenedAsync`, if the
  connection is a `SqlConnection`, execute
  `sp_set_session_context` for **both** keys, read-only:
  `OrganizationId` = context org (or NULL when absent) and
  `UserId` = context user (or NULL when absent). Setting both
  keys unconditionally — including explicit NULLs — is the
  pooled-leak defence: a reused pooled connection can never
  silently retain a previous tenant because every open overwrites
  both keys before any query runs, and read-only prevents later
  code on that connection from changing them. (Driver pool reset
  is the second line, not the only one; data-model.md's "reset by
  the driver" is treated as a claim CI must prove, acceptance 4.)
- **Ordering rule:** the ambient scope must be established before
  the DbContext first opens its connection. Api middleware and
  per-iteration job DI scopes guarantee this; beginning a scope
  after a connection is already open does not retroactively
  change that connection's context (read-only), so code must not
  switch tenant mid-DbContext — a new DI scope/DbContext is the
  only supported switch. Stated here because it is the subtlest
  correctness rule in T3.
- **SQLite substitute:** interceptor checks provider/connection
  type and no-ops. Test names/comments state it proves nothing
  about session context or RLS, same labelling as T2.
- **T2 bootstrap helper:** kept narrow and unchanged in T3,
  sharing one extracted `SessionContextSetter` with the
  interceptor so the SQL exists once. Reasoning: it works, uses
  dedicated connections that sidestep read-only/pool interplay,
  and refactoring the login path in the same change that
  introduces the interceptor would mix two risks local tests
  cannot separate. This deviates from T2 design §5's "T3 replaces
  its internals" expectation; the replacement is deferred to T4,
  when invitation-accept adds the second bootstrap write and the
  general pattern can be proven against both. Callers
  (`IMembershipBootstrap`) are untouched either way.
- Migrations/health checks: migrator connection is owner-login
  and intentionally context-free; health checks open their own
  connections and touch no tenant tables. Neither goes through
  the interceptor with a tenant, and neither may acquire one
  accidentally via ambient state — the interceptor only fires on
  the app DbContext's connections.

## 6. TenantScopedSql (Dapper/raw SQL) — decision 2 (RESOLVED: (a) build now)

Pack T3 and ADR-004 put the helper in T3; decision 2 asks whether
to follow the pack or defer to T7 analytics, the first real
caller.

- (a) *Build minimal helper now (recommended).* Add Dapper as a
  centrally pinned package (Infrastructure only). API shape:
  `TenantScopedSql.QueryAsync<T>(string sql, object? parameters)`
  and a scalar/execute sibling only if tests need it — no
  speculative surface. The helper: requires `HasTenant` (throws
  otherwise); requires the SQL to contain the `@OrganizationId`
  predicate token (case-insensitive) and rejects SQL without it;
  rejects caller-supplied parameters named OrganizationId (the
  helper owns that parameter); adds `@OrganizationId` from
  context; executes over the DbContext's connection
  (`Database.GetDbConnection()`, opened through EF so the §5
  interceptor sets session context — RLS then backstops even a
  predicate the token check let through, e.g. `@OrganizationId`
  present but in a comment; that residual hole is named in §9).
  No production caller in T3; unit tests pin the validation
  rules, one CI integration test runs a real query.
- (b) Defer to T7; interim rule "no Dapper/raw SQL in production
  at all", enforced by the same architecture scan with an empty
  helper allow-list. Less unused code, but the first analytics
  author then designs the guard under deadline pressure, and
  pack acceptance 6 is explicitly not met in T3.
- Either way the architecture scan (§8) covers Dapper entry
  points plus EF raw SQL (`FromSqlRaw`, `ExecuteSqlRaw`,
  `SqlQueryRaw`) and direct `SqlCommand` construction, with the
  allow-list naming today's legitimate sites: T2 bootstrap
  helper, health checks, migration RLS SQL generation. New sites
  fail the build until reviewed onto the list.

## 7. Permission policies and the sample endpoint — decisions 3 and 5 (RESOLVED: (a) minimal scaffolding; 403 tenant.forbidden)

FR-1.5 ("every API endpoint enforces role permissions
server-side") is cited by pack T3, but the pack's T3 scope list
contains no policy work and T4 is "roles, invitations, switch
organization, audit". Boundary proposed (decision 3):

- (a) *Minimal scaffolding in T3 (recommended):* permission
  constants + static role→permission map + ASP.NET Core policy
  handler reading role from `ITenantContext` (never from client
  input), with exactly the permissions existing endpoints need:
  `adaccounts.read` (Viewer+) for the sample endpoint. Existing
  T2 endpoints keep their current `[Authorize]` semantics
  (register/login/refresh anonymous; logout/me/create-org any
  authenticated user incl. no-org). T4 then adds
  member/invitation/switch/audit permissions and endpoints; the
  map grows per task, never speculatively for T5+ features.
  Controllers declare the permission, never the role
  (architecture §3).
- (b) Defer all policies to T4; sample endpoint requires only an
  authenticated token with an org. Simpler T3, but FR-1.5 starts
  a task late and the sample endpoint demonstrates isolation
  without demonstrating authorization.

Sample endpoint (read-only, creates nothing; T5 owns connect):

- `GET /api/v1/ad-accounts` → caller's tenant accounts only:
  id, channel, externalAccountId, displayName, currency, status,
  lastSyncUtc, lastError. `EncryptedCredential` is never selected
  into the DTO (FR-2.1 rule, applied from the first read).
- `GET /api/v1/ad-accounts/{id}` → same shape; another tenant's
  id, or a nonexistent id, returns identical 404 problem details
  (api-contract: existence is not revealed).
- Application use case + store interface; EF query under the
  global filter (no explicit org `Where` — the point is proving
  the plumbing; the store test would catch a missing filter).
  Seed data for tests is inserted via test fixtures under
  explicit scopes, not via any new endpoint.
- **No-org token (decision 5):** pack prompt says 401 when
  `org_id` is missing; api-contract says 401 = unauthenticated,
  403 = forbidden; T2 design §4 said forbidden. Recommended:
  **403 `tenant.forbidden`** — the token is valid, the caller has
  no tenant yet, and architecture §3's own error example is
  `tenant.forbidden`. A token with an org but insufficient role
  (not reachable for Viewer+ `adaccounts.read`; reachable once
  T4 adds Admin+ permissions) is also 403, with the same code
  family. Whichever the user picks is pinned by API tests so the
  contract stops contradicting itself.

## 8. Guards: architecture tests

Extending the existing `ArchitectureTests` source-scan style
(proven capable of failing in T0), each new scan ships with a
synthetic-violation test:

1. **Tenant-from-client scan:** request DTO types in
   Application/Api (types named `*Request`) must not declare
   `OrganizationId`/`TenantId` properties; Api controllers must
   not bind `[FromQuery]`/`[FromHeader]` parameters with those
   names. Response DTOs are exempt (memberships legitimately
   return organizationId). Plus a behavioural API test: org id
   supplied in query, body and header to the sample endpoint
   changes nothing.
2. **IgnoreQueryFilters scan:** zero production occurrences
   outside the allow-list (initially empty).
3. **Raw-SQL/Dapper scan:** §6 allow-list only.
4. **Claims-access scan:** `org_id` claim reads only in the Api
   tenant middleware (and token minting); use cases consume
   `ITenantContext`. Prevents a second, divergent tenant source.
5. Existing dependency-rule test unchanged; Domain still has no
   packages. `ITenantContext` in Application referencing Domain
   `Role` is within the allowed direction.

Scans are grep-level by design (fast, no Roslyn dependency);
their limits are stated in §9 — they catch the obvious bypass,
RLS + review catch the rest.

## 9. What could still bypass the filter (pack deliverable, drafted now)

To be finalised in the implementation report and README:

- Raw SQL/Dapper that satisfies the `@OrganizationId` token check
  without a real predicate (comment/string literal) — RLS is the
  backstop on SQL Server; on SQLite nothing catches it, which is
  why SQLite results are never isolation proof.
- `IgnoreQueryFilters` added later without allow-list review —
  scan-gated, RLS-backstopped, still a code-review item.
- Non-tenant tables: Organization/AppUser/RefreshToken have no
  filter and no RLS. Loading an Organization by a client-supplied
  id would leak its existence/settings; rule: org rows are loaded
  only via context org id or membership joins.
- Ambient scope misuse: beginning a scope after the connection
  opened (§5), parallel multi-tenant fan-out, or forgetting
  disposal in a long-lived flow. Tests pin the supported
  patterns; misuse remains possible in future job code.
- Session context is app-asserted: RLS + filter protect against
  forgotten predicates and cross-tenant ids, not against a
  compromised application or a leaked migrator login (ADR-002/
  009 caveat, unchanged).
- Cached data (Redis, T7) and MCP tool arguments (T12) are
  future tenant surfaces this change does not cover; both inherit
  the "tenant only from context/token" rule when they arrive.

## 10. Worker and Mcp hosts

- **Worker:** register persistence + tenant services; heartbeat
  unchanged. No job logic in T3. The contract future jobs follow
  (T6 sync, T10 anomaly, T16 optimizer): loop organizations,
  fresh DI scope per org, `BeginOrganization(orgId)` before
  resolving the DbContext, dispose both per iteration. A unit
  test exercises exactly that shape against SQLite so T6 inherits
  a proven pattern, not a paragraph.
- **Mcp:** no persistence/auth wiring in T3 (host stays
  health-only). Contract recorded for T12: report-token claims
  (`org_id`, role, report id — mcp-design.md) populate the same
  ambient context via middleware; tool arguments never carry a
  tenant. Wiring it now would add unused DB configuration to a
  host whose security design is T12's whole point.

## 11. Testing strategy

Local (this VM, no Docker/SQL Server):

- **Unit:** context resolution from claims (org/no-org/bad role),
  scope nesting/disposal/async-flow/parallel isolation, filter
  model discovery = RLS protected set (13+1), filter parameter
  not baked-in, SaveChanges stamping matrix (stamp/match/
  mismatch/no-context/modify-move/delete/membership-user-only),
  TenantScopedSql validation rules, architecture scans +
  synthetic violations.
- **SQLite API tests (WebApplicationFactory):** sample endpoint
  list isolation A vs B, detail 404 cross-tenant = 404
  nonexistent, no-org token status per decision 5, client-supplied
  org id ignored in query/body/header, Membership union semantics
  under the EF filter, job-scope-cleared query returns zero rows.
  Every test name/comment states: app-layer proof only, not RLS.
- **Reqnroll:** tenant-isolation feature mirroring the spec
  scenarios that can run on the substitute host.

CI-only (Testcontainers, written in T3, skip-with-reason locally):

- IgnoreQueryFilters query in Org A context returns no Org B rows
  (RLS backstop, acceptance 3).
- Pool size 1: Org A request → Org B request → no-tenant request
  on one pooled connection; each sees only its own / zero rows;
  Membership user-context does not leak into the next request
  (acceptance 4).
- Interceptor sets both session-context keys (asserted via
  `SESSION_CONTEXT()` readback on the app login) and read-only
  prevents in-connection change.
- TenantScopedSql real query returns only tenant rows; a
  predicate-less raw query through the helper is rejected before
  execution.
- T2 bootstrap paths still pass under real RLS with the
  interceptor registered (regression: login membership read,
  create-org write).
- SaveChanges cross-tenant write throws in app layer; the same
  write attempted via raw SQL is blocked by RLS BLOCK predicate.

Until CI runs, every DB-barrier claim above is UNVERIFIED and the
completion report must say so in those words. Local green proves
the application barrier only.
