# AdPilot

Multi-tenant ad analytics platform unifying Google Ads, Meta Ads and
Amazon Ads: mock connectors, ingestion/normalization, analytics dashboard,
anomaly detection, MCP-secured AI reports and budget recommendations.

Source of truth: [`docs/prd.md`](docs/prd.md) and the engineering pack in
[`docs/`](docs/) (`architecture.md`, `data-model.md`, `api-contract.md`,
`mcp-design.md`, `task-backlog.md`). Requirement IDs (FR/NFR/US/SEC/ADR)
in code and tests refer to those documents.

Development from T2 onward uses OpenSpec (proposal before code, one
change per task): baseline specs of current behaviour live in
[`openspec/specs/`](openspec/specs/), the active change proposal in
[`openspec/changes/`](openspec/changes/), and project conventions in
[`openspec/project.md`](openspec/project.md). `openspec validate --all`
must pass before committing.

**Status: Tasks T2 (authentication + organizations) and T3 (tenant
context + isolation plumbing) implemented and archived** (OpenSpec
changes `t2-auth-organizations` and `t3-tenant-context`, approved
2026-12-20, archived after CI verification — GitHub Actions run
50643723645 on commit 11f8e86, both jobs success). T2: register, login, refresh with rotation + reuse
detection, logout, create-organization, `GET /me`. T3: tenant identity
only from validated claims or explicit job scope, EF global query
filter over all 14 protected entities (Membership dual predicate),
SaveChanges stamp/reject rules, session-context connection interceptor,
`TenantScopedSql` raw-SQL door, permission scaffolding
(`adaccounts.read`), and the sample `GET /api/v1/ad-accounts` endpoint.
Invitations/switching/audit are T4; frontend and the Python AI service
arrive in later tasks (see `docs/task-backlog.md`).

## Prerequisites

- .NET SDK 10.0.x (pinned in `global.json`)
- Docker + Docker Compose (for SQL Server 2022, Redis, and the full stack)
- Node 22 and Python 3.12 later (Vue web app T8, AI service T13)

## Run

Full stack (SQL Server, Redis, API, Worker, MCP):

```bash
cp deploy/.env.example deploy/.env   # set a local MSSQL_SA_PASSWORD
docker compose -f deploy/docker-compose.yml up --build
# API:    http://localhost:5000/api/v1/health/live
# Ready:  http://localhost:5000/api/v1/health/ready
# MCP:    http://localhost:5100/health/live
# ELK (optional): docker compose -f deploy/docker-compose.yml --profile elk up
```

API only, without Docker (readiness will report 503 naming the missing
dependencies, which is the correct behaviour):

```bash
dotnet run --project src/AdPilot.Api
curl -i http://localhost:5000/api/v1/health/live
curl -i http://localhost:5000/api/v1/health/ready
```

Every response carries `X-Correlation-Id` (echoed if you send one), and
logs are structured JSON with `ServiceName` and `CorrelationId`.
OpenAPI is served in Development at `/openapi/v1.json`.

Auth configuration (`Auth:*`, T2): `Auth:Issuer`, `Auth:Audience`,
`Auth:AccessTokenMinutes` (15), `Auth:RefreshTokenDays` (7) in
`appsettings.json`; `Auth:SigningKey` is a secret (at least 32
characters) supplied via user-secrets/environment locally
(`Auth__SigningKey`, see `deploy/.env.example`) and Key Vault on Azure —
never committed. Outside Development the API fails fast without it; in
Development an ephemeral per-process key is generated if unset.

## Test

```bash
dotnet build adpilot.sln -warnaserror
dotnet test tests/AdPilot.UnitTests        # incl. architecture dependency-rule test
dotnet test tests/AdPilot.Specs            # Reqnroll BDD scenarios
dotnet test tests/AdPilot.IntegrationTests # Testcontainers; needs Docker (runs in CI)
```

CI (`.github/workflows/ci.yml`) restores, builds with warnings as errors,
runs unit + spec + integration tests, and validates the compose file.

## Repository layout

```
docs/                       PRD + engineering pack (source of truth)
src/AdPilot.Domain/         entities/invariants; no dependencies, no packages
src/AdPilot.Application/    use cases, DTOs, interfaces  -> Domain
src/AdPilot.Infrastructure/ EF/Dapper, Redis, connectors, health checks -> Application
src/AdPilot.Api/            HTTP API host (port 5000)    -> Infrastructure + Application
src/AdPilot.Worker/         background jobs host         -> Infrastructure + Application
src/AdPilot.Mcp/            MCP tool server host (5100)  -> Infrastructure + Application
tests/AdPilot.UnitTests/        unit + architecture tests
tests/AdPilot.IntegrationTests/ Testcontainers integration tests
tests/AdPilot.Specs/            Reqnroll BDD scenarios (PRD user stories)
deploy/                     docker-compose.yml, Dockerfiles, ELK profile, .env.example
```

Dependency rule: references point inward only. A unit test parses every
`src/*.csproj` and fails the build on a forbidden reference
(`tests/AdPilot.UnitTests/ArchitectureTests.cs`).

Package versions are pinned centrally in `Directory.Packages.props`;
`Directory.Build.props` enables nullable reference types and
warnings-as-errors for every project.

## Verification status (T3 + CI, honest)

Verified on the development VM (.NET SDK 10.0.405, no Docker available):

- `dotnet build adpilot.sln` — succeeds, 0 warnings / 0 errors.
- Tests (2026-12-20): UnitTests 101/101 (schema/RLS model tests, T2
  identity, T3 tenant context/filter/SaveChanges/TenantScopedSql/
  ad-accounts API + architecture source scans with synthetic-violation
  proofs), Specs (Reqnroll) 8/8, IntegrationTests 1 passed + 26 skipped
  (RLS, auth-bootstrap and T3 tenant-context suites skip with reason
  where Docker is absent). `openspec validate --all` 4/4. Test
  projects use xunit v3 on Microsoft.Testing.Platform.
- Identity/tenant API tests run against EF Core SQLite in-memory as a
  substitute database: they prove endpoint/token/filter logic only
  and prove NOTHING about SQL Server RLS, SESSION_CONTEXT, pooled-
  connection behaviour, or the ADR-009 bootstrap predicates. Those
  run in CI (Testcontainers).
- Offline migration proof: `dotnet ef migrations script --idempotent`
  output committed at `deploy/sql/initial-create.sql` — 17 tables,
  composite tenant FKs, named indexes, enum/measure check constraints,
  and FILTER + BLOCK(insert/update) predicates for all 14 protected
  tables, generated from the EF model (`ITenantOwned` /
  `IBridgeTenantOwned`), not hand-listed.
- Membership has dual-predicate RLS (ADR-009): reads allow the session
  OrganizationId OR UserId context (login sets UserId only, after
  password verification, so a user sees exactly their own memberships);
  writes require the OrganizationId context, so user context alone can
  never insert/update a membership. Bootstrap writes (org creation,
  invitation accept) set the org context server-side in T2/T3.
- API run locally: `/api/v1/health/live` 200; `/api/v1/health/ready` 503
  naming `sqlserver` and `redis` (absent here, failing fast as designed);
  `X-Correlation-Id` generated and echoed; JSON log lines carry
  `ServiceName` + `CorrelationId`.
- MCP host `/health/live` 200; Worker starts and logs.

Verified in GitHub Actions (GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20), both jobs success):

- `docker compose up` end-to-end (compose-smoke job): Dockerfiles
  built, stack up, Api readiness reporting SQL Server + Redis
  healthy, Mcp health OK.
- Migration applying to real SQL Server and RLS enforcement at
  runtime, via the Testcontainers integration step (RLS, T2
  auth-bootstrap, T3 IgnoreQueryFilters backstop, pool-size-1 leak
  test, interceptor readback). These suites skip locally (no Docker
  on the dev VM) and run in CI. Exact CI test counts are not
  readable without auth (run logs), so none are claimed; CI now
  appends each test step's summary to the run's step summary for
  future runs.

NOT verified yet:

- ELK profile (full wiring is T15).

No secrets are committed: local credentials come from `deploy/.env`
(git-ignored) or environment variables.

## What could still bypass the tenant filter (T3)

- Raw SQL satisfying the `@OrganizationId` token check without a real
  predicate (token in a comment/string): RLS backstops it on SQL
  Server; on SQLite nothing catches it — SQLite results are never
  isolation proof.
- `IgnoreQueryFilters` added later without allow-list review:
  architecture-scan gated (zero production sites today), RLS-backstopped,
  still a code-review item.
- Non-tenant tables (Organization/AppUser/RefreshToken) have no filter
  and no RLS: org rows must only ever be loaded via the context org id
  or membership joins, never a client-supplied id.
- Ambient scope misuse: beginning a scope after the connection opened,
  parallel multi-tenant fan-out, or forgetting disposal in a long-lived
  flow. Tests pin the supported patterns; misuse remains possible in
  future job code.
- Session context is app-asserted: filter + RLS protect against
  forgotten predicates and cross-tenant ids, not against a compromised
  application or a leaked migrator login.
- Cached data (Redis, T7) and MCP tool arguments (T12) are future
  tenant surfaces; both inherit "tenant only from context/token".
