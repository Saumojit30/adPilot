<!-- Exported faithfully from AdPilotEngineeringPack.docx (2026-12-20), task-backlog tab. Requirement IDs preserved. -->

# Task backlog and Antigravity prompts

## How to work with Antigravity

Before Task 0, export the five tabs of this doc and the PRD as Markdown into a docs folder in the repository (prd.md, architecture.md, data-model.md, api-contract.md, mcp-design.md). Every prompt points the agent at those files, so the documents stay the single source of truth and drift becomes visible.

Prompt template

ROLE: You are implementing one task in the AdPilot repository.
CONTEXT: Read docs/ first (prd.md, architecture.md, data-model.md,
  api-contract.md, mcp-design.md). They are the source of truth.
  If code and docs disagree, stop and report; do not guess.
TASK: <ID and title>
GOAL: <one sentence outcome>
REQUIREMENTS: <PRD requirement IDs this satisfies>
SCOPE: <projects and files to create or change>
CONSTRAINTS: <layering, tenancy, security and style rules that apply>
ACCEPTANCE: <tests that must pass, written as Given/When/Then>
OUT OF SCOPE: <what not to touch>
DELIVERABLE: working code and tests; commands to run them; a short list of
  decisions you made; any deviation from docs/ with the reason.

Review checklist for every delivery (about 30 minutes: tests first, then the diff, then run it)

- ☐ A clean clone builds, and docker compose up plus dotnet test pass

- ☐ The change satisfies the cited requirement IDs and adds nothing extra

- ☐ Project references obey the dependency rule

- ☐ The tenant is never read from a request body, query or tool argument; every query is filtered and RLS covers the table

- ☐ No secrets, tokens, passwords or credentials in logs, responses or the repository

- ☐ Errors are problem details with a code; no stack traces or SQL text leak

- ☐ Tests would fail if the feature broke, and include a negative and a cross-tenant case where relevant

- ☐ Names are clear, methods small, no dead code or unused packages

- ☐ Any behavior that differs from the docs is recorded by changing the doc or adding an ADR in the same change

## Task backlog

Each task is small enough for one Antigravity session and ends with tests you can run. Your effort is review time only; the agent does the typing. Tasks T0 to T14 total about 10 hours of review, which fits the 15-hour budget with room for the documents.

| ID | Task | Depends on | PRD | Your review (h) | Phase | Done when |
| --- | --- | --- | --- | --- | --- | --- |
| T0 | Repo scaffold, Compose, health, CI | none | NFR-8, 10, 12 | 0.5 | Foundation | docker compose up gives a healthy API; CI green |
| T1 | Schema migrations and row-level security | T0 | NFR-1 | 0.5 | Foundation | RLS isolation tests pass as the app login |
| T2 | Register, login, refresh, create organization | T1 | FR-1.1, 1.2 | 0.5 | Foundation | Auth scenarios pass, refresh reuse detected |
| T3 | Tenant context, EF filter, session context | T1, T2 | NFR-1, FR-1.5 | 1.0 | Foundation | Cross-tenant tests pass, pooled connection does not leak |
| T4 | Roles, invitations, switch organization, audit | T3 | FR-1.3 to 1.6 | 0.5 | Foundation | US-1 scenarios pass |
| T5 | Connector interface, mock connectors, seed generator | T1 | FR-2.1 to 2.3 | 0.5 | Foundation | Deterministic seed with the 3 seeded anomalies |
| T6 | Normalizer, idempotent upsert, SyncRun, worker job | T3, T5 | FR-3.1 to 3.5 | 0.75 | Foundation | US-3 scenarios pass; backfill twice gives no duplicates |
| T7 | Analytics API with Redis cache | T6 | FR-4.1 to 4.4 | 0.75 | Insight | Totals match raw sums; cache invalidated after sync |
| T8 | Vue shell: login, org switch, guards, API client | T4 | FR-1.4 | 0.5 | Insight | Login and switching work against the real API |
| T9 | Vue dashboard pages | T7, T8 | FR-4.1 to 4.4 | 0.75 | Insight | US-4 and US-5 scenarios pass |
| T10 | Anomaly detector and alerts API | T6 | FR-5.1 to 5.3 | 0.75 | Insight | Seeded anomalies found, no false alerts on weekends | — implemented 2026-12-21 (OpenSpec t10-anomaly-alerts), CI-verified (run 51246132951), archived 2026-12-23 |
| T11 | Vue alerts screen | T10, T8 | FR-5.2, 5.3 | 0.5 | Insight | Acknowledge, snooze, dismiss work |
| T12 | MCP server: tools, token validation, tests | T7, T10 | FR-6.1, 6.2 | 1.0 | Insight | SEC-1 to SEC-8 pass |
| T13 | AI service: MCP client, LLM adapter, validator | T12 | FR-6.3, 6.4 | 1.0 | Insight | SEC-9 to SEC-12 pass with the fake LLM |
| T14 | Reports API and UI | T13, T8 | FR-6.3, 6.5 | 0.75 | Insight | US-7 scenarios pass end to end |
| T15 | Structured logging checks and ELK profile | T0 | FR-9.1, 9.2 | 0.5 | Harden | One Kibana view filtered by tenant |
| T16 | Budget recommendations (rule-based) | T7 | FR-7.1 to 7.3 | 1.0 | Harden or later | US-8 scenarios pass |

If time slips, drop T15 and T16 first, then PDF export and drill-down, exactly as the cut order in the PRD roadmap says. T3 and T12 carry the most risk, so give them the most review time.

## Antigravity prompts for Tasks 0 to 3

These four create the foundation everything else rests on; paste each into Antigravity in order and review before starting the next.

### T0 Repository scaffold, local runtime and CI

ROLE: You are implementing one task in the AdPilot repository.
CONTEXT: Read docs/ first. architecture.md sections 2, 3 and 6 are the source of truth.
TASK: T0 Repository scaffold, local runtime and CI
GOAL: A fresh clone runs docker compose up and shows a healthy API.
REQUIREMENTS: NFR-8, NFR-10, NFR-12
SCOPE:
- Solution adpilot.sln with projects Domain, Application, Infrastructure, Api,
  Worker, Mcp and test projects UnitTests, IntegrationTests, Specs (Reqnroll),
  exactly as in architecture.md section 2. Current LTS .NET. Directory.Build.props
  with nullable enabled and warnings as errors; .editorconfig.
- Api: Serilog JSON console logs enriched with service name and CorrelationId.
  Middleware reads X-Correlation-Id or creates one and returns it as a response
  header. Unhandled exceptions return RFC 9457 problem details with a code field.
  OpenAPI document in Development. GET /api/v1/health/live and /api/v1/health/ready;
  ready checks SQL Server and Redis and reports which one failed (503).
- Worker and Mcp: minimal hosts that start and log; Mcp also exposes /health/live.
- deploy/docker-compose.yml: sqlserver 2022 with healthcheck, redis, api, worker, mcp.
  Configuration through .env.example. No secrets committed. Do not add ai-service
  or web yet.
- An architecture test in UnitTests that fails when a project references another
  against the dependency rule in architecture.md section 2.
- GitHub Actions workflow: restore, build, unit tests, integration tests with
  Testcontainers.
- README: prerequisites, run, test, repository layout.
CONSTRAINTS: No business logic. Follow the layering rules. Pin package versions.
ACCEPTANCE:
- Given a clean clone, when I run docker compose up, then /api/v1/health/ready
  returns 200 within 60 seconds.
- Given Redis is stopped, when I call /health/ready, then it returns 503 and names redis.
- Given any request, then the response carries X-Correlation-Id and the log line
  for that request contains the same value.
- Given a forbidden project reference is added, then the architecture test fails.
- dotnet test passes locally and in CI.
OUT OF SCOPE: authentication, tables, frontend, AI service.
DELIVERABLE: working code and tests; commands to run them; decisions made;
  deviations from docs/ with reasons.

### T1 Schema migrations and row-level security

ROLE: You are implementing one task in the AdPilot repository.
CONTEXT: Read docs/. data-model.md is the source of truth for every table,
  column, index and constraint. architecture.md ADR-002 explains tenancy.
TASK: T1 Schema migrations and row-level security
GOAL: The full schema exists, created by EF Core migrations, with SQL Server
  row-level security on every tenant table.
REQUIREMENTS: NFR-1, FR-3.3
SCOPE:
- Domain entities and EF Core configurations for every table in data-model.md
  section Tables by area. Enums stored as strings with check constraints.
  Composite foreign keys that include OrganizationId; unique keys and indexes
  exactly as in Indexes and constraints. Introduce an ITenantOwned marker
  interface for entities that carry OrganizationId.
- A migration step that creates the Security schema, the predicate function and
  a security policy with filter and block predicates for every tenant table. The
  list of tenant tables must be generated from the model (ITenantOwned), so a new
  tenant table cannot be forgotten.
- Two SQL logins: migrator (owner, used only for migrations) and app (not
  db_owner, DML only; AuditLog gets INSERT and SELECT only). Two connection
  strings in configuration. In Development the API applies migrations on start
  with the migrator connection string.
CONSTRAINTS: Domain has no package references. No repositories or endpoints yet.
ACCEPTANCE (integration tests with Testcontainers SQL Server):
- Given an empty database, when migrations run, then they succeed.
- Given rows for orgs A and B inserted by the migrator, when the app login sets
  SESSION_CONTEXT to A, then SELECT on every tenant table returns no B rows.
- Given context A, when the app login inserts a row with OrganizationId B, then
  it fails.
- Given no session context, when the app login selects from a tenant table, then
  it returns zero rows.
- Given a metric for the same campaign and date already exists, when a second is
  inserted, then the unique key rejects it.
- Given a metric whose campaign belongs to another organization, then the
  foreign key rejects it.
- Given the app login, when it updates or deletes an AuditLog row, then it fails.
OUT OF SCOPE: endpoints, seed data, business logic.
DELIVERABLE: as in the template.

### T2 Authentication and organizations

ROLE: You are implementing one task in the AdPilot repository.
CONTEXT: Read docs/. api-contract.md (Identity endpoints and examples),
  architecture.md section 3 and ADR-005, and PRD user stories US-1 and US-2.
TASK: T2 Register, login, refresh, logout, create organization, GET /me
GOAL: A person can register, sign in, create an organization and call /me.
REQUIREMENTS: FR-1.1, FR-1.2
SCOPE:
- Endpoints exactly as in api-contract.md: POST /auth/register, /auth/login,
  /auth/refresh, /auth/logout, POST /organizations, GET /me.
- Password hashing with the framework hasher or Argon2id; password rules
  validated with FluentValidation; generic message on wrong credentials.
- Access token JWT valid 15 minutes with claims sub, org_id and role; refresh
  token random 256-bit, stored hashed, valid 7 days, rotated on every use. If a
  rotated-out token is used again, revoke the whole chain.
- POST /organizations creates the Organization and an Owner Membership in one
  transaction and returns tokens scoped to the new organization.
- Rate limit login to 5 attempts per minute per IP and email.
- Signing keys and lifetimes come from configuration; nothing secret in the repo.
- These endpoints touch only non-tenant tables (AppUser, RefreshToken) plus the
  organization creation path; do not read a tenant from any request field.
CONSTRAINTS: Use the layering rules. Return problem details with codes
  (auth.invalid_credentials, validation.failed). Never log passwords or tokens.
ACCEPTANCE (Reqnroll scenarios plus integration tests):
- Given a new email, when I register and log in, then I receive access and
  refresh tokens and /me shows my user.
- Given a wrong password, then 401 with a generic message.
- Given a refresh token, when I refresh, then I get a new pair and the old token
  no longer works.
- Given I reuse an old refresh token, then 401 and every token in the chain is
  revoked.
- Given a weak password, then 400 with a field error.
- Given I create an organization, then I am its Owner and my new token carries
  its org_id.
- Given an expired access token, then 401.
OUT OF SCOPE: invitations, role changes, switching organization (T4).
DELIVERABLE: as in the template.

### T3 Tenant context and isolation plumbing

ROLE: You are implementing one task in the AdPilot repository.
CONTEXT: Read docs/. architecture.md section 3 (Tenant context, Data isolation),
  ADR-002 and ADR-004; data-model.md Row-level security.
TASK: T3 Tenant context, EF Core global filter and SQL session context
GOAL: Tenant isolation is enforced by shared code and a second barrier in SQL,
  and a test suite proves it.
REQUIREMENTS: NFR-1, FR-1.5
SCOPE:
- ITenantContext in Application; an implementation that reads org_id and role
  from the validated claims. Tenant endpoints return 401 if org_id is missing.
- EF Core global query filter applied by convention to every ITenantOwned entity.
  SaveChanges stamps OrganizationId from the context and throws if an entity
  carries a different one.
- A connection interceptor that calls sp_set_session_context with key
  OrganizationId, read-only, every time a connection is opened.
- A TenantScopedSql helper for Dapper queries that always adds the tenant
  predicate and parameter. An architecture test fails if Dapper is used outside
  this helper.
- ITenantScope for background jobs: using (scope.Begin(orgId)) sets the context
  and clears it on dispose.
- A sample endpoint GET /api/v1/ad-accounts returning the tenant's accounts, and
  a 404 (not 403) when a resource id belongs to another tenant.
CONSTRAINTS: No code path may take a tenant from a body, query string or header.
ACCEPTANCE (integration tests with Testcontainers):
- Given Org A and Org B each have ad accounts, when an Org A user calls
  GET /ad-accounts, then only A accounts are returned.
- Given an Org A token, when it requests an Org B ad account id, then 404.
- Given a query that calls IgnoreQueryFilters, when run in Org A context, then
  Org B rows are still not returned because of row-level security.
- Given a connection pool of size 1, when two sequential requests use different
  organizations, then the second sees only its own data.
- Given a job scope for Org A, when it ends, then the context is cleared and a
  query returns no rows.
- Given a Dapper query outside TenantScopedSql, then the architecture test fails.
OUT OF SCOPE: roles and invitations (T4), ad account creation, analytics.
DELIVERABLE: as in the template, plus a short note on anything that could still
  bypass the filter.
