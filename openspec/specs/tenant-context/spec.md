# tenant-context Specification

## Purpose
Application-layer tenant barrier (T3, archived 2026-12-20): tenant
identity only from validated JWT claims or explicit job scope, EF
global query filter over all 14 protected entities, SaveChanges
stamp/reject rules, session-context connection interceptor, and the
`TenantScopedSql` raw-SQL door. DB-barrier behaviour (RLS backstop,
pooled-connection leak, interceptor readback) is CI-verified via
Testcontainers (GitHub Actions run 50643723645 on commit 11f8e86,
both jobs success); SQLite results prove the application barrier
only.

## Requirements

### Requirement: Tenant identity comes only from verified claims or explicit scope (NFR-1)

The system SHALL resolve the active tenant (organization, user,
role) solely from validated JWT claims (`sub`, `org_id`, `role`)
per request, or from an explicit `ITenantScope` begun by
background/bootstrap code. No endpoint, DTO or use case SHALL
accept a tenant identifier from a request body, query string,
route or header, and architecture tests SHALL fail if one is
introduced.

#### Scenario: Client-supplied organization id is ignored

- **WHEN** an Org A token calls `GET /api/v1/ad-accounts` with
  Org B's id supplied in the query string, body or a header
- **THEN** the response contains only Org A accounts, exactly as
  if the supplied id were absent

#### Scenario: Tenant field in a request DTO fails the build

- **WHEN** a request DTO declares an `OrganizationId` or
  `TenantId` property, or a controller binds one from query/header
- **THEN** the architecture test fails, naming the offending type
  (proven capable of failing on a synthetic violation)

#### Scenario: Job scope sets and clears the tenant

- **WHEN** a background job begins a scope for Org A, queries,
  and disposes the scope
- **THEN** queries inside the scope see Org A rows, and a tenant
  query after disposal returns zero rows (context cleared,
  fail-closed)

### Requirement: EF global query filter on every tenant-owned entity (NFR-1)

The EF model SHALL apply a global query filter, derived from the
`ITenantOwned`/`IBridgeTenantOwned` markers rather than a
hand-maintained list, to all 14 protected entities. Org-only
entities SHALL filter on the context organization (zero rows when
no organization context exists); Membership SHALL mirror its
dual-predicate RLS (organization context OR user context),
(decision 1 resolved 2026-12-20: dual predicate).

#### Scenario: Filtered set equals the RLS protected set

- **WHEN** the EF model is inspected in unit tests
- **THEN** exactly the 13 org-only entities plus Membership carry
  a query filter, matching the RLS protected tables, so a new
  tenant entity cannot gain one barrier without the other

#### Scenario: Cross-tenant rows are invisible through EF

- **WHEN** Org A and Org B each have ad accounts and a query runs
  under an Org A context with no explicit organization predicate
- **THEN** only Org A accounts are returned; under no context,
  zero accounts are returned (app-layer proof on the local
  substitute database; RLS backstop is CI-verified)

#### Scenario: Membership filter mirrors the dual predicate

- **WHEN** memberships are queried under user context only, org
  context only, both, and neither
- **THEN** visibility matches ADR-009 exactly: own memberships
  across organizations; that organization's members; the union;
  zero rows respectively

#### Scenario: IgnoreQueryFilters is still blocked by RLS

- **WHEN** a query calls `IgnoreQueryFilters` under an Org A
  context against real SQL Server
- **THEN** Org B rows are still not returned, because row-level
  security is the second barrier (CI-verified via Testcontainers;
  UNVERIFIED locally, and production `IgnoreQueryFilters` call
  sites are forbidden by architecture scan)

### Requirement: SaveChanges stamps and rejects cross-tenant writes (NFR-1)

Saving a tenant-owned entity SHALL stamp `OrganizationId` from
the context when unset, SHALL throw before any SQL runs when a
preset `OrganizationId` differs from the context, when no
organization context exists, or when an update attempts to move
a row to another organization. Membership writes SHALL require
an organization context; a user-only scope SHALL NOT write
memberships, mirroring the org-only BLOCK predicate (ADR-009).
Strictness per decision 4 (resolved 2026-12-20: stamp-if-empty, reject mismatch/no-context/move).

#### Scenario: Cross-tenant write is rejected in the app layer

- **WHEN** code under an Org A context adds or modifies an entity
  carrying Org B's `OrganizationId` and calls SaveChanges
- **THEN** it throws a tenant-mismatch error and nothing is
  written; the same write attempted via raw SQL is blocked by
  the RLS BLOCK predicate (CI-verified; app-layer throw verified
  locally)

#### Scenario: Forgotten job scope fails closed

- **WHEN** a tenant entity is saved with no organization context
  established
- **THEN** SaveChanges throws rather than writing an untenanted
  or guessed-tenant row

### Requirement: Session context set on every SQL Server connection (NFR-1, ADR-002)

Every connection opened by the application DbContext SHALL have
`SESSION_CONTEXT` keys `OrganizationId` and `UserId` set
read-only from the tenant context before any query runs, with
explicit NULL for an absent value, so a pooled connection can
never retain a previous request's tenant. The ambient scope
SHALL be established before the connection opens; switching
tenant requires a new DbContext.

#### Scenario: Pooled connection does not leak tenant context

- **WHEN** a connection pool of size 1 serves sequential requests
  for Org A, then Org B, then no tenant, against real SQL Server
- **THEN** each sees only its own rows, and the no-tenant request
  sees zero tenant rows, with no Membership user-context leakage
  (CI-verified via Testcontainers; UNVERIFIED locally — SQLite
  has no session context)

#### Scenario: Session context is read-only in-connection

- **WHEN** code on an opened app connection attempts to change
  the `OrganizationId` session context
- **THEN** SQL Server rejects the change, and the tenant for that
  connection remains the one the interceptor set (CI-verified)

### Requirement: Raw SQL only through the tenant-scoped helper (ADR-004)

Dapper and raw-SQL execution in production code SHALL occur only
through `TenantScopedSql` (which requires a tenant context and
an `@OrganizationId` predicate and injects the parameter from
context) or a named allow-list (T2 bootstrap helper, health
checks, migration SQL). An architecture test SHALL fail on
Dapper/raw-SQL use outside the helper and allow-list. Decision 2 resolved 2026-12-20: helper built in T3.

#### Scenario: Dapper outside the helper fails the build

- **WHEN** production code calls Dapper or EF raw SQL outside
  `TenantScopedSql` and the allow-list
- **THEN** the architecture test fails, naming the file (proven
  capable of failing on a synthetic violation)

#### Scenario: Helper rejects unscoped SQL

- **WHEN** `TenantScopedSql` is given SQL without the
  `@OrganizationId` predicate, a caller-supplied OrganizationId
  parameter, or no tenant context
- **THEN** it throws before executing anything

### Requirement: Sample tenant endpoint proves isolation and authorization (FR-1.5)

`GET /api/v1/ad-accounts` and `GET /api/v1/ad-accounts/{id}`
SHALL return only the caller-tenant's accounts, never including
the encrypted credential, and SHALL declare the `adaccounts.read`
permission (Viewer and above) rather than checking roles inline,
(decision 3 resolved 2026-12-20: minimal scaffolding in T3). Another tenant's id SHALL return
the same 404 as a nonexistent id. A valid token with no active
organization SHALL be rejected with 403 `tenant.forbidden`
(decision 5 resolved 2026-12-20).

#### Scenario: List returns only the caller's tenant accounts

- **WHEN** Org A and Org B each have ad accounts and an Org A
  Viewer token calls `GET /api/v1/ad-accounts`
- **THEN** only Org A accounts are returned, with connection
  health fields and no credential material

#### Scenario: Cross-tenant id is indistinguishable from nonexistent

- **WHEN** an Org A token requests an Org B ad-account id, and
  separately a random nonexistent id
- **THEN** both responses are identical 404 problem details,
  revealing nothing about Org B

#### Scenario: No-organization token cannot use tenant endpoints

- **WHEN** an authenticated zero-membership user (token without
  `org_id`) calls `GET /api/v1/ad-accounts`
- **THEN** the response is 403 `tenant.forbidden` and no data is returned,
  while `GET /me` and `POST /organizations` remain usable
