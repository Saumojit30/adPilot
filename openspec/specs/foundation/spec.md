# foundation Specification

## Purpose

The T0 scaffold as built (`5aa72fa`): solution layering, host
behaviour, health endpoints, correlation IDs, problem details,
structured logging, and the local/CI runtime definitions. Records
current reality, including what is written but not yet run
(compose-up and CI have never executed — no Docker on the
development VM). Source: `docs/architecture.md` §2/§3/§6,
NFR-8, NFR-10, NFR-11, NFR-12.

## Requirements

### Requirement: Layered solution with enforced dependency direction

The system SHALL consist of six source projects (Domain, Application,
Infrastructure, Api, Worker, Mcp) and three test projects (UnitTests,
IntegrationTests, Specs), with references pointing inward only:
Api/Worker/Mcp depend on Infrastructure and Application, Infrastructure
depends on Application, Application depends on Domain, and Domain
depends on nothing and references no packages (NFR-11).

#### Scenario: Forbidden reference fails the build

- **WHEN** a project reference violating the dependency rule is added
  (for example Api → Domain)
- **THEN** the architecture unit test fails, naming the forbidden
  reference (proven in T0 by temporarily adding Api → Domain)

#### Scenario: Clean build is warning-free

- **WHEN** `dotnet build adpilot.sln` runs with warnings-as-errors
- **THEN** it succeeds with 0 warnings and 0 errors, with nullable
  reference types enabled and package versions pinned centrally in
  `Directory.Packages.props`

### Requirement: Health endpoints report liveness and dependency readiness

The Api SHALL expose `GET /api/v1/health/live` (process up) and
`GET /api/v1/health/ready` (SQL Server and Redis reachable), and the
Mcp host SHALL expose `GET /health/live`. Readiness checks SHALL fail
fast with a timeout rather than hang when a dependency is absent.

#### Scenario: Liveness succeeds without dependencies

- **WHEN** `GET /api/v1/health/live` is called with no SQL Server or
  Redis running
- **THEN** it returns 200 with a Healthy status

#### Scenario: Readiness names the failed dependencies

- **WHEN** `GET /api/v1/health/ready` is called while SQL Server and
  Redis are absent
- **THEN** it returns 503 within a few seconds, naming `sqlserver`
  and `redis` as unhealthy (verified locally in T0/T1; the success
  path is CI-verified — compose-smoke readiness in GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20))

### Requirement: Correlation ID on every request and log line

The system SHALL read `X-Correlation-Id` from the request or generate
one, return it as a response header, and include it in structured
JSON log lines together with the service name (NFR-8, FR-9.1).

#### Scenario: Supplied correlation ID is echoed and logged

- **WHEN** a request carries `X-Correlation-Id: t0-check-123`
- **THEN** the response header echoes `t0-check-123` and the JSON log
  line for the request contains the same `CorrelationId` and
  `ServiceName`

#### Scenario: Missing correlation ID is generated

- **WHEN** a request carries no `X-Correlation-Id`
- **THEN** the response carries a generated one

### Requirement: Errors are RFC 9457 problem details

Unhandled exceptions SHALL return RFC 9457 problem details with a
stable `code` field, and SHALL NOT leak stack traces or SQL text.

#### Scenario: Unhandled exception shape

- **WHEN** a request triggers an unhandled exception
- **THEN** the response is `application/problem+json` with type,
  title, status, detail, code and correlationId, and no stack trace

### Requirement: OpenAPI served in Development

The Api SHALL serve its OpenAPI document in the Development
environment (verified: `/openapi/v1.json` returns 200 locally).

#### Scenario: OpenAPI document available in Development

- **WHEN** the Api runs in Development and `/openapi/v1.json` is
  requested
- **THEN** it returns 200 with the OpenAPI document

### Requirement: Worker and Mcp hosts start and log

The Worker SHALL start as a background host emitting structured JSON
logs, and the Mcp host SHALL start and answer `/health/live`. Neither
contains business logic yet (jobs arrive in T6, MCP tools in T12).

#### Scenario: Hosts start cleanly

- **WHEN** the Worker and Mcp hosts are started
- **THEN** the Worker logs with its service name and shuts down
  cleanly on SIGTERM, and Mcp `/health/live` returns 200

### Requirement: Local runtime and CI are defined and CI-verified

The repository SHALL define a Docker Compose stack (SQL Server 2022
with healthcheck, Redis, api, worker, mcp, ELK behind an optional
profile), Dockerfiles, a `.env.example` with no committed secrets,
and a GitHub Actions workflow that restores, builds with
warnings-as-errors, runs unit/spec/integration tests, validates
the compose file, and runs a compose-up smoke job (NFR-10, NFR-12).

#### Scenario: Compose and CI execution is verified in GitHub Actions

- **WHEN** the stack is brought up with `docker compose up` or the
  workflow runs in GitHub Actions
- **THEN** both succeed — verified by GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20): build-and-test and
  compose-smoke jobs success (Dockerfiles built, stack up, Api
  readiness healthy, Mcp health OK). The ELK profile remains
  UNVERIFIED (full wiring is T15)
