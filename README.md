# AdPilot

**One dashboard for Google Ads, Meta Ads, and Amazon Ads — with same-day anomaly alerts, AI reports whose every number is verified, and a budget simulator that turns history into decisions.**

[![CI](https://github.com/Saumojit30/adPilot/actions/workflows/ci.yml/badge.svg)](https://github.com/Saumojit30/adPilot/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![SQL Server 2022](https://img.shields.io/badge/SQL%20Server-2022-CC2927)
![Vue 3](https://img.shields.io/badge/Vue%203-TypeScript-42B883)
![Python FastAPI](https://img.shields.io/badge/FastAPI-Python%203.12-009688)

A team running ads on three platforms normally checks three dashboards, exports three spreadsheets, and still notices a spend spike two days late — in the invoice. AdPilot connects each organization's ad accounts, normalizes every platform's metrics into one decimal-exact model, and serves analytics, alerts, cited AI reports, and budget simulation on top. Many organizations share one deployment, but database row-level security guarantees each one sees only its own data — in the dashboard, in the cache, and in AI reports alike.

## Features

- **Unified analytics dashboard** — spend, conversions, ROAS, and CPA across Google, Meta, and Amazon in one view: KPI cards with previous-period change, trend chart split by channel, channel breakdown, server-paginated campaign table, and campaign drill-down to daily numbers. Date presets (7/30/60 days) plus custom ranges; money is exact decimal end to end, never float.
- **Anomaly alerts** — after every sync, a detector compares each day against a trailing 14-day median/MAD baseline and flags spend spikes, CTR crashes, and conversion collapses with plain-language explanations ("Spend ₹18,240 vs expected ₹6,010"). Weekend dips and noise stay silent. Alerts are in-app with an open-count badge; acknowledge, snooze, or dismiss them from the alerts page.
- **Cited AI reports** — an Analyst writes a prompt and date range; generation runs as a background job. The LLM can reach data only through secured, read-only MCP tools, and a numeric validator rejects any figure that doesn't trace back to a tool result — every number in the saved report carries a `[tc:N]` citation, and invented numbers fail the report instead of reaching the client. Reports export as Markdown with a citation footer.
- **Budget Reallocation Simulator** — fits a diminishing-returns response curve (`revenue = a · spend^b`) per channel from your own history, then lets you drag channel sliders with the total budget locked, or auto-optimize to the split where marginal ROAS equalizes. Every projection carries a confidence grade, an impact range, and extrapolation warnings; scenarios can be saved, accepted, or rejected with an audit trail.
- **Multi-tenant by construction** — shared-schema SQL Server with row-level security (15 FILTER / 30 BLOCK predicates) plus application-level tenant filters: two independent barriers, so a forgotten `WHERE` clause still cannot leak another organization's rows. Cross-tenant IDs return the same 404 as nonexistent ones.
- **Roles, invitations, audit** — Owner/Admin/Analyst/Viewer permission matrix enforced per endpoint, hashed single-use invitations, organization switching with membership re-validation, and an append-only audit log written in the same transaction as every security action.
- **Reliable ingestion** — platform-native payloads (Google cost in micros, Amazon in cents, Meta decimal strings) normalized once at ingestion; idempotent upserts so re-syncing never double-counts; raw payloads stored replayable; bounded retries; connection health tracked per account.

## Architecture

```mermaid
flowchart TB
    subgraph clients["Clients"]
        VUE["Vue 3 SPA<br/>dashboard · campaigns · alerts<br/>reports · budget simulator"]
        API_C["API consumers"]
    end

    subgraph hosts[".NET 10 hosts (modular monolith)"]
        API["AdPilot.Api<br/>REST API :5000"]
        WORKER["AdPilot.Worker<br/>sync · anomaly sweep<br/>report generation"]
        MCP["AdPilot.Mcp<br/>MCP server :5100<br/>4 read-only tools"]
    end

    subgraph layers["Layers — references point inward only"]
        APP["AdPilot.Application<br/>use cases, DTOs, interfaces"]
        DOM["AdPilot.Domain<br/>entities, invariants, no dependencies"]
        INFRA["AdPilot.Infrastructure<br/>EF Core, Dapper, Redis, connectors"]
    end

    subgraph data["Data"]
        SQL[("SQL Server 2022<br/>shared schema + row-level security<br/>15 protected tables")]
        REDIS[("Redis<br/>analytics + simulator cache<br/>fail-open")]
    end

    subgraph external["External"]
        ADS["Google / Meta / Amazon Ads<br/>mock connectors"]
        AI["Python FastAPI AI service :8000<br/>LLM loop · numeric validator<br/>curve fitting + optimizer"]
        ELK["ELK profile (optional)<br/>Elasticsearch · Logstash · Kibana"]
    end

    VUE -->|"same-origin /api/v1"| API
    API_C --> API
    API --> APP
    WORKER --> APP
    MCP --> APP
    APP --> DOM
    INFRA --> APP
    API --> INFRA
    WORKER --> INFRA
    MCP --> INFRA
    INFRA --> SQL
    INFRA --> REDIS
    WORKER -->|"sync accounts"| ADS
    WORKER -->|"generate report<br/>(10-min report token)"| AI
    AI -->|"MCP tool calls<br/>tenant-scoped token"| MCP
    API -->|"simulate (service token)"| AI
    API -.->|"JSON logs"| ELK
    WORKER -.->|"JSON logs"| ELK

    classDef optional stroke-dasharray: 5 5,fill:#f6f8fa,color:#57606a;
    class ELK optional;
```

The dependency rule is enforced by an architecture test that parses every project file and fails the build on a forbidden reference: hosts → Infrastructure + Application → Domain → nothing.

## How it works

1. **Connect** — an Admin connects an ad account; the credential is encrypted with AES-256-GCM, bound to the account row, and never shown again.
2. **Sync** — the Worker backfills 60 days, then syncs incrementally with a 3-day overlap for restated data. Re-syncing the same day overwrites in place; it never double-counts.
3. **See** — the dashboard aggregates reporting-currency sums (FX rate stamped per row at ingestion), deriving ratios from summed values at read time. Aggregates are cached in Redis under organization-scoped keys and invalidated by generation increment on every sync; if Redis is down, reads fail open to the database.
4. **Get alerted** — the anomaly detector evaluates the full sync window after each sync, plus an hourly safety-net sweep. Dedupe guarantees re-syncs update open alerts in place and never resurrect ones you dismissed.
5. **Decide** — the Budget Simulator fits response curves in the AI service from tenant-scoped history the API sends it (the AI service never touches the database), and projects baseline vs. reallocated outcomes with confidence and warnings.
6. **Report** — report generation is queued; the Worker claims the job and mints a short-lived, report-bound token at claim time — your login token never reaches the AI. The AI service writes the report using only the MCP tools, the validator checks every figure, and the result (or an honest failure with violations) is saved immutably with its tool-call log.

## Tech stack

| Area | Technology |
| --- | --- |
| API / Worker / MCP hosts | C# on .NET 10, ASP.NET Core, modular monolith |
| Data access | EF Core (commands), Dapper (analytics reads through one tenant-guarded SQL door) |
| Database | SQL Server 2022, shared-schema multi-tenancy + row-level security |
| Cache | Redis — analytics and simulator aggregates, fail-open |
| Frontend | Vue 3 + TypeScript + Vite + Pinia + Vue Router, ECharts, custom CSS design tokens (light/dark), no component library |
| AI service | Python 3.12, FastAPI, official MCP client, LLM adapter (deterministic fake by default; OpenAI-compatible provider by configuration), Decimal numeric validator, numpy curve fitting |
| MCP server | Official `ModelContextProtocol.AspNetCore` SDK, stateless Streamable HTTP |
| Auth | JWT HS256 access tokens (15 min), rotating hashed refresh tokens with reuse revocation, PBKDF2 password hashing |
| Logging | Serilog structured JSON, correlation IDs, RFC 9457 problem details |
| Tests | xunit v3, Reqnroll BDD, Testcontainers (real SQL Server), Vitest + MSW, pytest, Playwright |
| Delivery | Docker Compose, GitHub Actions CI |

## Quick start

Requirements: Docker with Compose, ~4 GB free RAM (SQL Server is the hungry one).

```bash
git clone https://github.com/Saumojit30/adPilot.git
cd adPilot/deploy
cp .env.example .env
```

Edit `.env` and set:

| Variable | What it is |
| --- | --- |
| `MSSQL_SA_PASSWORD` | SQL Server SA password (8+ chars, upper/lower/digit/symbol) |
| `ADPILOT_AUTH_SIGNING_KEY` | JWT signing key, 32+ characters (`openssl rand -base64 48`) |
| `ADPILOT_CREDENTIAL_ENCRYPTION_KEY` | AES-256-GCM key for ad-account credentials (`openssl rand -base64 32`) |
| `ADPILOT_MCP_SIGNING_KEY` | Report-token signing key, 32+ characters (Worker + MCP only) |
| `ADPILOT_AI_SERVICE_TOKEN` | Shared token between the API and the AI service (simulator) |
| `ADPILOT_SEED_ENABLED` | Set to `true` for the demo dataset below |

No LLM key is needed: the AI service runs a deterministic fake LLM by default, so reports generate offline at zero cost. To use a real provider, set `ADPILOT_LLM_PROVIDER=openai-compatible` plus `ADPILOT_LLM_API_KEY` and `ADPILOT_LLM_MODEL` (Groq/OpenAI/Anthropic-compatible endpoints).

```bash
docker compose up --build
```

Migrations and seed run automatically on first boot; the Worker syncs the seeded accounts within about a minute, so dashboard KPIs populate shortly after login. Open **http://localhost:8080** and sign in with the seeded demo account:

- **Email:** `a-owner@adpilot.local`
- **Password:** `AdPilot!Demo2026`

Demo tour: Dashboard KPIs → Campaigns → click a campaign for its daily chart → Alerts (seeded High-severity alerts; acknowledge one and watch the badge) → Budget Simulator (drag the sliders, then Auto-Optimize) → Reports → generate a report and open its citations → switch organization in the top bar and see a different tenant's data.

| Service | URL |
| --- | --- |
| Web app | http://localhost:8080 |
| API | http://localhost:5000 (health: `/api/v1/health/live`, readiness: `/api/v1/health/ready`) |
| MCP server | http://localhost:5100 (`/health/live`) |
| AI service | http://localhost:8000 (`/health/live`) |
| SQL Server / Redis | localhost:1433 / localhost:6379 |

The optional ELK log-aggregation profile starts with `docker compose --profile elk up` (Kibana on http://localhost:5601).

## Security highlights

- **Tenant isolation at two barriers** — ambient tenant context from validated token claims drives EF Core global query filters and guarded raw SQL; SQL Server RLS FILTER/BLOCK predicates with read-only session context enforce the same boundary in the database, including a dual-predicate rule for Membership so login can find your organizations without ever letting a user write themselves into another one.
- **AI access is read-only and report-bound** — the LLM never sees a user token or a database connection. It calls four MCP tools with a 10-minute token scoped to one report, one organization, and the requester's current role; tenant and role come from token claims, never tool arguments. Every tool call writes a fail-closed audit row.
- **Numbers are verified, not trusted** — the report validator requires a citation for every figure, checks it against the cited tool result with Decimal arithmetic, and recomputes derived figures from both cited inputs. Tool output is treated as untrusted data, so prompt injection through campaign names doesn't steer the report.
- **Secrets stay secret** — ad-account credentials are AES-256-GCM ciphertext at rest and never returned or logged; signing keys come from environment configuration and the hosts fail fast outside Development without them; invitation and report tokens are hashed or short-lived and never appear in logs.
- **Money is never a float** — decimal strings at every API boundary (including internal service calls), one sanctioned conversion for chart geometry in the frontend, lint-enforced.

## Project structure

```
src/
  AdPilot.Domain/          entities and invariants; no dependencies
  AdPilot.Application/     use cases, DTOs, interfaces
  AdPilot.Infrastructure/  EF Core, Dapper, Redis, connectors, encryption
  AdPilot.Api/             REST API host
  AdPilot.Worker/          sync, anomaly sweep, report generation
  AdPilot.Mcp/             MCP tool server host
web/                       Vue 3 SPA (dashboard, campaigns, alerts,
                           reports, budget simulator, ad accounts)
ai-service/                Python FastAPI: report generation + validator,
                           simulator curve fitting and optimizer
tests/
  AdPilot.UnitTests/       unit + architecture/security scans
  AdPilot.Specs/           Reqnroll BDD scenarios
  AdPilot.IntegrationTests/  Testcontainers against real SQL Server/Redis
deploy/                    Docker Compose, Dockerfiles, nginx, SQL scripts,
                           optional ELK profile, CI smoke scripts
docs/                      PRD, architecture, data model, API contract,
                           MCP design
openspec/                  spec-driven change proposals and baseline specs
```

## Testing

```bash
dotnet build adpilot.sln -warnaserror
dotnet test tests/AdPilot.UnitTests        # unit + architecture scans
dotnet test tests/AdPilot.Specs            # BDD scenarios
dotnet test tests/AdPilot.IntegrationTests # Testcontainers; needs Docker
cd web && npm ci && npm test               # Vitest
cd ai-service && pip install -r requirements-dev.txt && pytest
```

Current suite: **428 .NET unit tests, 34 BDD scenarios, 73 frontend tests, 43 Python tests**, plus Testcontainers integration tests that prove RLS enforcement, cache isolation, and claim concurrency against real SQL Server and Redis in CI. GitHub Actions builds with warnings as errors, runs every suite, and brings the full Compose stack up for browser-level smoke tests. Development follows a spec-driven workflow: every feature starts as a reviewed OpenSpec proposal with acceptance criteria before code, and `openspec validate --all` gates each change.

## Limitations

- Ad platform connectors are deterministic mocks emitting platform-native payload shapes — the connector contract, normalization, and sync pipeline are real, but no live Google/Meta/Amazon API calls are made yet.
- Alerts are in-app only (no email delivery), and report export is Markdown (no PDF).
- The ELK profile is wired in Compose but not yet verified end to end.
- One browser-level CI test (seeded dashboard KPIs in the Compose stack) is a known open issue; the application suites above are green, and CI status is shown honestly by the badge.

## Documentation

- [Product requirements](docs/prd.md) — problem, users, functional and non-functional requirements
- [Architecture](docs/architecture.md) — structure, cross-cutting design, and decision records
- [Data model](docs/data-model.md) — tables and tenancy enforcement in SQL
- [API contract](docs/api-contract.md) — endpoints and payload shapes
- [MCP design](docs/mcp-design.md) — how the AI reads data safely
- [OpenSpec specs](openspec/specs/) — baseline behaviour specs

## Status

AdPilot is a portfolio-grade build: a complete, working multi-tenant analytics platform with mock ad-platform data, built spec-first with honest verification labels throughout the docs. No license file is included yet — all rights reserved by the author.
