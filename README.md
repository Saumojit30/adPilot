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

**Status: Task T2 (authentication + organizations) implemented** under
OpenSpec change `t2-auth-organizations` (approved 2026-12-20; not yet
archived — archive after user review / CI verification). Register, login,
refresh with rotation + reuse detection, logout, create-organization and
`GET /me` are live in the Api (JWT HS256, framework PBKDF2 hasher, login
rate limiting, ADR-009 bootstrap paths). Tenant-context plumbing is T3,
invitations/switching/audit are T4, frontend and the Python AI service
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

## Verification status (T2, honest)

Verified on the development VM (.NET SDK 10.0.405, no Docker available):

- `dotnet build adpilot.sln` — succeeds, 0 warnings / 0 errors.
- Tests (2026-12-20): UnitTests 48/48 (schema/RLS model tests, T2
  identity unit + API tests, architecture test), Specs (Reqnroll) 5/5,
  IntegrationTests 1 passed + 21 skipped (RLS + auth-bootstrap suites
  skip with reason where Docker is absent). Test projects use xunit v3
  on Microsoft.Testing.Platform (in-process runner).
- T2 identity API tests run against EF Core SQLite in-memory as a
  substitute database: they prove endpoint/token/lifecycle logic only
  and prove NOTHING about SQL Server RLS, SESSION_CONTEXT, or the
  ADR-009 bootstrap predicates. Those run in CI (Testcontainers).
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

NOT verified yet (no Docker on the dev VM):

- `docker compose up` end-to-end, SQL Server/Redis health success path.
- Migration actually applying to SQL Server, RLS enforcement at runtime,
  the Testcontainers RLS suite, and the T2 auth-bootstrap paths under
  real RLS (written; skip locally without Docker, run in CI).
- GitHub Actions CI run (workflow is written; repo is local-only so far).
- ELK profile (full wiring is T15).

No secrets are committed: local credentials come from `deploy/.env`
(git-ignored) or environment variables.
