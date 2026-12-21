<!-- Exported faithfully from AdPilotEngineeringPack.docx (2026-12-20), architecture tab. Requirement IDs preserved. -->

# AdPilot Engineering Pack

Dec 19, 2026 · @Jit

## 1. Assumptions and how this pack maps to the PRD

This pack turns the PRD into buildable detail: each tab answers one question a developer would ask on day one, and every item cites PRD requirement IDs.

| Tab | Answers | PRD link |
| --- | --- | --- |
| Architecture | What are the parts, the rules between them and the decisions behind them? | Sections 5, 6, 8 |
| Data model | What tables exist, how is tenancy enforced in SQL? | FR-1 to FR-7, NFR-1 |
| API contract | What can the frontend call? | FR-1 to FR-7 |
| MCP design | How does the AI read data safely? | FR-6, NFR-3, NFR-9 |
| Task backlog | What do we build first, and what do I tell Antigravity? | Section 10 |

Assumptions made because the open questions were unanswered. Change any of these and the affected tabs need an update.

| ID | Assumption | Effect if it changes |
| --- | --- | --- |
| A1 | Hosted LLM API behind an ILlmClient interface in the AI service | Only the adapter class changes |
| A2 | Monorepo, one Git repository | Compose and CI paths change |
| A3 | Structured JSON logs from day one; ELK runs as an optional Compose profile | None for code; ELK tasks move earlier |
| A4 | About 1.5 hours a day, so your effort per task is review time, not typing time | Backlog sizing |
| A5 | Current LTS runtimes: .NET 10, Node 22, Python 3.12, SQL Server 2022 in Docker | Verify on your machine; .NET 8 also works with no design change |
| A6 | v1 is read-only against ad platforms and uses synthetic data | Real connectors become Phase 3 |

## 2. Solution structure

One repository, six .NET projects with a strict dependency direction, one Python service and one Vue app.

adpilot/
  docs/                      PRD, ADRs, openapi.yaml, data-model.md
  src/
    AdPilot.Domain/          entities, value objects, no dependencies
    AdPilot.Application/     use cases, DTOs, interfaces (ITenantContext, IChannelConnector)
    AdPilot.Infrastructure/  EF Core, Dapper queries, Redis, connectors, JWT, email stub
    AdPilot.Api/             controllers, auth, middleware, OpenAPI
    AdPilot.Worker/          hosted jobs: sync, anomaly, optimizer
    AdPilot.Mcp/             MCP server (tools, token validation)
  tests/
    AdPilot.UnitTests/
    AdPilot.IntegrationTests/   Testcontainers SQL Server and Redis
    AdPilot.Specs/              BDD scenarios (Reqnroll) from the user stories
  ai-service/                FastAPI app, MCP client, ILlmClient adapter, validator, pytest
  web/                       Vue 3 + TypeScript + Vite + Pinia + Vue Router
  deploy/                    docker-compose.yml, Dockerfiles, elk/ profile

Dependency rule. References point inward only: Api, Worker and Mcp depend on Infrastructure and Application; Infrastructure depends on Application; Application depends on Domain; Domain depends on nothing. A test in the unit suite fails the build if a forbidden reference appears.

| Project | Owns | Must not |
| --- | --- | --- |
| Domain | Entities, enums, invariants | Reference EF Core, ASP.NET or any package |
| Application | Use cases, validators, interfaces | Know about HTTP, SQL or Redis |
| Infrastructure | Database, cache, connectors, token service | Contain business rules |
| Api | Routing, authentication, mapping to DTOs | Query the database directly |
| Worker | Scheduling and job orchestration | Duplicate logic that belongs in Application |
| Mcp | Tool definitions, token checks, output shaping | Accept a tenant identifier from the caller |

## 3. Cross-cutting design

These rules apply to every module, so they are decided once here and enforced by shared code rather than repeated in each feature.

| Concern | Design |
| --- | --- |
| Tenant context | An ITenantContext reads org_id and role from the validated JWT claims for each request; background jobs set it explicitly per tenant they process. There is no code path that reads a tenant from a request body or query string. |
| Authentication | Access token (JWT, 15 minutes) plus refresh token (7 days, stored as a hash, rotated on every use, revoked on reuse). Passwords hashed with Argon2id or PBKDF2 via the framework hasher. |
| Authorization | Permission policies such as campaigns.read, adaccounts.write, reports.create. A static map assigns permissions to Viewer, Analyst, Admin, Owner; controllers declare the permission, never the role. |
| Data isolation | EF Core global query filter on OrganizationId; an interceptor runs sp_set_session_context on every opened connection so SQL Server row-level security acts as a second barrier; raw SQL goes through one helper that injects the tenant predicate. |
| Errors | RFC 9457 problem details with a stable code field (for example tenant.forbidden, validation.failed); no stack traces or SQL text in responses. |
| Validation | FluentValidation on every command and query DTO; reject unknown enum values and date ranges over 366 days. |
| Logging | Serilog JSON to console; every line carries TenantId, UserId, CorrelationId and service name. The browser sends X-Correlation-Id, or the API creates one, and it follows the call into the AI service and MCP server. |
| Configuration | appsettings plus environment variables; secrets from user-secrets locally and Key Vault on Azure; nothing secret is committed. |
| Time and money | All timestamps UTC; metric dates stored as date; money as decimal(18,4) with a currency code; micros and cents converted inside connectors. |
| Idempotency | Metric loads use an upsert on the natural key (organization, campaign, date), so reruns and backfills never duplicate rows. |
| Testing | Unit tests for rules, integration tests against real SQL Server in Testcontainers, BDD scenarios copied from the PRD acceptance criteria. |

## 4. Data pipeline and AI workflow

Data flows one way, from ad platform to dashboard, and the AI reads only what the pipeline has already stored and verified.

Ingestion pipeline (per ad account, per day)

- The scheduler creates a SyncRun for each connected account and sets the tenant context for that organization.

- The channel connector fetches the date range and returns raw records; failures retry three times with exponential backoff.

- The raw payload is stored in RawIngestion as JSON so a bug in the normalizer can be fixed and replayed without calling the platform again.

- The normalizer maps channel fields to the unified schema (for example Google cost in micros divided by 1,000,000).

- Campaigns are upserted, then daily metrics are upserted on the natural key (organization, campaign, date).

- The SyncRun is marked Succeeded or Failed with an error summary; one account failing never stops the others.

- After success, Redis keys for that organization are invalidated and an anomaly job is queued.

Anomaly and optimization jobs

- For each campaign and metric, compute the median and median absolute deviation over the previous 14 days.

- Score today’s value as a robust z-score; create an alert above the threshold set by the organization’s sensitivity.

- Nightly, the optimizer ranks channels by marginal ROAS and pacing and writes recommendations that stay Pending until a person decides.

AI report workflow

- A user submits a prompt and date range; the API stores a Report with status Queued and returns its id immediately.

- The API mints a short-lived report token (audience mcp, read scope, organization and report id) and calls the AI service.

- The AI service connects to the MCP server with that token and lists the tools allowed for the user’s role.

- The model plans and calls tools, at most 8 calls per report; each result carries a toolCallId.

- The model drafts the report with a citation to a toolCallId beside every figure.

- The validator checks every number against the tool results; a failure triggers one regeneration with the errors fed back, then a flagged fallback.

- The report, its tool-call log, prompt version and model name are saved; status becomes Completed. The frontend polls GET /reports/{id}.

## 5. Architecture decision records

Each record states the context, the decision and what it costs, so you can defend the choice in an interview and revisit it when a constraint changes.

### ADR-001 Modular monolith plus a separate AI service

- Context: ten days of part-time work; one reviewer; the AI side uses Python and different scaling.

- Decision: API, Worker and MCP are separate processes built from one .NET solution; the AI service is its own deployable.

- Consequences: one codebase to test and review. You cannot scale modules independently until one is split out; the layering keeps that split cheap.

### ADR-002 Shared schema multi-tenancy with row-level security

- Context: isolation must be provable; DeltaX operates many multi-tenant SQL Server databases, so the pattern is familiar.

- Decision: one database, OrganizationId on every tenant table, EF global filter plus SQL Server RLS using SESSION_CONTEXT.

- Consequences: simplest to build and test. A noisy tenant affects others and the blast radius of a bug is larger than with a database per tenant, which stays the documented scale-up path.

### ADR-003 MCP server in C# over Streamable HTTP

- Context: the tool server must apply the same authentication and tenant filters as the API.

- Decision: build it with the official C# MCP SDK inside the .NET solution, served over Streamable HTTP with bearer tokens; the Python service uses the Python MCP client.

- Consequences: one tenant-enforcement codebase. stdio transport is rejected because it has no per-request authentication. Verify the SDK package names and versions when scaffolding.

### ADR-004 EF Core for commands, Dapper for analytics reads

- Context: dashboard aggregates are easier and faster as hand-written SQL; CRUD is faster to build with an ORM.

- Decision: EF Core with global filters for writes and simple reads; parameterized Dapper queries for aggregates, only through a helper that adds the tenant predicate.

- Consequences: faster dashboards. Raw SQL can skip the EF filter, which is why RLS is mandatory and a test scans for queries that bypass the helper.

### ADR-005 JWT access tokens with rotating refresh tokens

- Context: stateless API calls, but logout and theft recovery must work.

- Decision: 15-minute access token carrying org_id and role; refresh token stored hashed and rotated; switching organization issues a new token.

- Consequences: tenant is never in the URL. Role changes take effect at the next refresh, up to 15 minutes later.

### ADR-006 Asynchronous report generation

- Context: LLM calls with tool loops take tens of seconds and can fail.

- Decision: POST /reports returns immediately; the client polls; status is Queued, Running, Completed or Failed.

- Consequences: no HTTP timeouts and easy retries. The frontend needs a polling state.

### ADR-007 Statistical anomaly detection before machine learning

- Context: no real labelled data; explanations must be plain language.

- Decision: rolling median and median absolute deviation per campaign and metric, with severity bands.

- Consequences: explainable and testable with synthetic data; it ignores weekly seasonality at first, so v1 compares against the same weekday when 4 weeks of history exist. (T10 recorded deferral: same-weekday baselines deferred — 4 samples is a noisy median, and directional rules + relative gates already absorb the -20% weekend dip, proven by the seeded acceptance; revisit if false alerts appear. US-6's "14-day average" is colloquial story text; the implemented baseline is the median per this ADR and the API example.)

### ADR-008 Replaceable edges: connectors and LLM

- Context: real ad APIs need approvals; LLM vendors and prices change.

- Decision: IChannelConnector and ILlmClient interfaces, each with a mock or fake implementation used by tests and demos.

- Consequences: deterministic tests and demos. Real-world behavior such as rate limits is untested until real connectors exist.

### ADR-009 Membership dual-predicate row-level security

- Context: Membership is a bridge table (user + organization, agency users belong to many organizations) and login has a chicken-and-egg: minting a token that carries an organization requires reading the user's memberships before any tenant context exists. The data model originally contradicted itself (table list: Tenant=Yes; ERD text: outside the tenant boundary), and T1 initially excluded Membership from RLS. Exclusion leaves the most sensitive table (roles) protected by application checks alone, with no database second barrier.

- Decision: Membership is RLS-protected with a dual predicate. FILTER (reads): OrganizationId matches the session OrganizationId context OR UserId matches the session UserId context; login sets only UserId, after password verification, so a user sees exactly their own memberships, and normal requests set both. BLOCK (insert/update): organization context only — user context alone never permits a write, preventing self-insert as Owner into another organization. Bootstrap writes (organization creation with an app-generated GUID, invitation accept after token validation) set the OrganizationId session context server-side before writing. Discovery is model-driven: bridge entities implement IBridgeTenantOwned, org-only entities ITenantOwned, giving 13 org-only + 1 dual = 14 protected tables.

- Consequences: Membership gets the same defense-in-depth as every other tenant table, and the docs contradiction is resolved in favour of Tenant=Yes with a bridge exception. Costs: one special-case predicate function (fn_MembershipPredicate), a UserId session context that only Membership reads use, slightly more intricate T2/T3 bootstrap paths, and tests for each context combination (user-only, org-only, both, neither). Session context is asserted by the application, so RLS still protects against forgotten filters, not a compromised app — the same caveat as ADR-002.

## 6. Local runtime

One command, docker compose up, starts everything; ELK sits behind a profile so it costs memory only when you ask for it.

| Service | Image or build | Port | Notes |
| --- | --- | --- | --- |
| sqlserver | mcr.microsoft.com/mssql/server:2022-latest | 1433 | Needs EULA acceptance and about 2 GB of RAM; healthcheck before the API starts |
| redis | redis:7 | 6379 | No persistence needed locally |
| api | build src/AdPilot.Api | 5000 | Runs migrations on start in Development only |
| worker | build src/AdPilot.Worker | none | Same image base as api |
| mcp | build src/AdPilot.Mcp | 5100 | Reachable only from the Compose network |
| ai-service | build ai-service | 8000 | Needs LLM_API_KEY in an untracked .env |
| web | build web, served by Vite in dev | 5173 | Proxies /api to the API |
| elasticsearch, logstash, kibana | profile elk | 9200, 5044, 5601 | Start with docker compose --profile elk up |

On an Apple Silicon Mac, SQL Server for Linux runs under emulation in Docker Desktop; allow extra start-up time.

Environments. Local (Compose), CI (GitHub Actions: build, unit and integration tests with Testcontainers) and Azure (Phase 3: App Service or Container Apps, Azure SQL, Azure Cache for Redis, Key Vault). Nothing in code depends on Azure, so deployment is configuration.
