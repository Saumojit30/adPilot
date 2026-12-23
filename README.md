# AdPilot

**One dashboard for Google Ads, Meta Ads, and Amazon Ads — with same-day anomaly alerts, AI reports whose every number is verified, and a budget simulator that turns history into decisions.**

[![CI](https://github.com/Saumojit30/adPilot/actions/workflows/ci.yml/badge.svg)](https://github.com/Saumojit30/adPilot/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![SQL Server 2022](https://img.shields.io/badge/SQL%20Server-2022-CC2927)
![Vue 3](https://img.shields.io/badge/Vue%203-TypeScript-42B883)
![Python FastAPI](https://img.shields.io/badge/FastAPI-Python%203.12-009688)

Running ads on three platforms usually means three dashboards, three spreadsheets, and noticing a spend spike two days late — in the invoice.

AdPilot unifies all three into one view, per organization, with database-level tenant isolation.

## Features

- **Unified dashboard** — spend, conversions, ROAS, CPA across all channels, with trend charts and campaign drill-down.
- **Anomaly alerts** — spend spikes, CTR crashes, and conversion collapses flagged after every sync, in plain language. In-app only; acknowledge, snooze, or dismiss.
- **Cited AI reports** — the LLM reads data only through secured read-only tools, and a validator rejects any number that doesn't trace to a tool result. Export as Markdown.
- **Budget simulator** — drag channel sliders with the total locked, or auto-optimize. Every projection shows confidence and warnings.
- **Multi-tenant by construction** — SQL Server row-level security plus app-level tenant filters: two barriers, so a forgotten `WHERE` clause can't leak another organization's data.
- **Roles, invitations, audit** — Owner/Admin/Analyst/Viewer permissions, hashed single-use invitations, append-only audit log.
- **Reliable ingestion** — platform-native payloads normalized once; re-syncing never double-counts.

Details: [PRD](docs/prd.md) · [Architecture](docs/architecture.md) · [API contract](docs/api-contract.md)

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

An architecture test enforces the dependency rule: hosts → Infrastructure + Application → Domain → nothing.

## How it works

1. **Connect** — an Admin connects an ad account. Credentials are AES-256-GCM encrypted and never shown again.
2. **Sync** — the Worker backfills 60 days, then syncs incrementally. Re-syncing a day overwrites it; it never double-counts.
3. **See** — the dashboard serves cached aggregates (Redis, organization-scoped keys). If Redis is down, reads fail open to the database.
4. **Get alerted** — the anomaly detector runs after each sync, plus an hourly safety-net sweep.
5. **Decide** — the simulator fits response curves from your history and projects reallocated outcomes.
6. **Report** — generation is queued; the Worker mints a short-lived, report-bound token at claim time. Your login token never reaches the AI.

## Tech stack

| Area | Technology |
| --- | --- |
| Backend | C# / .NET 10 modular monolith — Api, Worker, MCP hosts |
| Data | SQL Server 2022 (RLS) · EF Core + Dapper · Redis cache |
| Frontend | Vue 3 + TypeScript + Vite, ECharts, custom CSS (light/dark) |
| AI service | Python 3.12 + FastAPI; fake LLM by default, real provider by config |
| Auth | JWT access tokens, rotating hashed refresh tokens, PBKDF2 |
| Delivery | Docker Compose, GitHub Actions CI |

Node is build tooling only (Vite/npm); nginx serves the built frontend — no Node runtime in production.

## Quick start

Requires Docker with Compose and ~4 GB free RAM.

```bash
git clone https://github.com/Saumojit30/adPilot.git
cd adPilot/deploy
cp .env.example .env   # set the passwords/keys listed in the file
docker compose up --build
```

Set `ADPILOT_SEED_ENABLED=true` in `.env` for demo data. No LLM key needed — reports run on a deterministic fake LLM by default.

Then open **http://localhost:8080** and sign in:

- **Email:** `a-owner@adpilot.local`
- **Password:** `AdPilot!Demo2026`

Migrations and seed run on first boot; KPIs populate within about a minute.

**Demo tour:** Dashboard → Campaigns → campaign chart → Alerts → Budget Simulator → Reports → switch organization (top bar) and see a different tenant's data.

## 90-second demo flow

Sign in with the seeded login above, then:

1. **Dashboard** — KPI cards (spend, conversions, ROAS, CPA) and the channel trend, populated by the Worker's first sync.
2. **Alerts** — seeded anomalies (Google spend spike, Meta CTR crash) with plain-language explanations. Click **Open in Simulator** on one.
3. **Budget Simulator** — the alert's channel is highlighted; drag its slider or apply the optimal split and watch projected revenue, confidence, and warnings update.
4. **Reports** — generate a report; every figure carries a `[tc:N]` citation verified against the data. **Copy Markdown** or **Export .md** to take it away.

| Service | URL |
| --- | --- |
| Web app | http://localhost:8080 |
| API | http://localhost:5000 |
| MCP server | http://localhost:5100 |
| AI service | http://localhost:8000 |

## Security highlights

- **Two tenant barriers** — app-level tenant filters plus SQL Server RLS. Cross-tenant IDs return the same 404 as nonexistent ones.
- **AI is read-only and report-bound** — four MCP tools, a 10-minute token scoped to one report and organization, every call audited fail-closed. See [MCP design](docs/mcp-design.md).
- **Numbers are verified** — every figure in a report needs a citation checked with Decimal arithmetic; invented numbers fail the report.
- **Secrets stay secret** — credentials encrypted at rest, never returned or logged; hosts fail fast without signing keys.
- **Money is never a float** — decimal strings at every API boundary, lint-enforced.

## Project structure

```
src/          .NET hosts + Domain / Application / Infrastructure layers
web/          Vue 3 frontend
ai-service/   Python FastAPI — reports, validator, simulator math
tests/        unit, BDD specs, Testcontainers integration
deploy/       Docker Compose, Dockerfiles, nginx, SQL scripts
docs/         PRD, architecture, data model, API + MCP design
openspec/     spec-driven change proposals and baseline specs
```

## Testing

**433 .NET unit tests · 34 BDD scenarios · 79 frontend tests · 45 Python tests**, plus Testcontainers integration tests against real SQL Server and Redis in CI.

```bash
dotnet test adpilot.sln
cd web && npm ci && npm test
cd ai-service && pip install -r requirements-dev.txt && pytest
```

Every feature starts as a reviewed OpenSpec proposal with acceptance criteria before code.

## Limitations

- Ad connectors are deterministic mocks — the pipeline is real, but no live Google/Meta/Amazon API calls yet.
- Alerts are in-app only (no email); report export is Markdown (no PDF).
- The optional ELK profile is wired but not yet verified end to end.

## Documentation

- [Product requirements](docs/prd.md)
- [Architecture](docs/architecture.md)
- [Data model](docs/data-model.md)
- [API contract](docs/api-contract.md)
- [MCP design](docs/mcp-design.md)
- [OpenSpec specs](openspec/specs/)

## Status

A complete, working multi-tenant analytics platform with mock ad-platform data, built spec-first. No license file yet — all rights reserved by the author.
