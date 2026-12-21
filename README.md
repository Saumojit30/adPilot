# AdPilot

**Multi-tenant ad analytics platform unifying Google Ads, Meta Ads, and Amazon Ads** — ingestion and normalization, analytics dashboard, anomaly alerts, MCP-secured AI reports, and budget recommendations, built as a .NET 10 modular monolith with database-enforced tenant isolation.

[![CI](https://github.com/Saumojit30/adPilot/actions/workflows/ci.yml/badge.svg)](https://github.com/Saumojit30/adPilot/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![SQL Server 2022](https://img.shields.io/badge/SQL%20Server-2022-CC2927)
![Vue 3](https://img.shields.io/badge/Vue%203-dashboard-42B883)
![Python FastAPI planned](https://img.shields.io/badge/FastAPI-planned-009688)

> **Status (2026-12-20):** Foundation tasks **T0–T3 are done, CI-verified, and archived**. **T4 (roles, invitations, org switching, audit) and T5 (connector interface, mock connectors, seed generator) are implemented and CI-verified** (run 50648709822), awaiting archive after review. **T6 (normalizer, idempotent ingestion, sync worker) is implemented and CI-verified** (run 50658275939), awaiting archive. **T7 (analytics API + Redis cache) is implemented and CI-verified** (run 50660377935), awaiting archive. **T8 (Vue shell) and T9 (dashboard pages) are implemented** under their approved OpenSpec changes and locally verified (Vitest/MSW + build); the first compose/Playwright CI run ([50667019942](https://github.com/Saumojit30/adPilot/actions/runs/50667019942)) **failed** compose-smoke (Api never became ready — seed-on-startup was fatal when first-boot migrations timed out); a bounded-retry fix is implemented locally and awaits CI verification on the next push. Build + web jobs were green in that run. **T10 (anomaly detector + alerts API) is implemented** under its approved OpenSpec change and locally verified (seeded acceptance: exactly 3 pinned alerts, controls silent); CI verification pending. **T11 (Vue alerts screen) is implemented** under its approved OpenSpec change and locally verified (Vitest/MSW + build); Playwright seeded-alerts smoke is written and CI-only until green. **T12 (MCP server) is implemented** under its approved OpenSpec change and locally verified (SEC-1–SEC-8 unit/host tests over fake stores; SEC-2 RLS + compose MCP smoke CI-only, unverified until green). **T13 (AI service) is implemented** under its approved OpenSpec change and locally verified (pytest 28/28, SEC-9–SEC-12 with fake LLM/MCP; compose generate smoke CI-only). **T14 (reports API + UI — final core task) is implemented** under its approved OpenSpec change and locally verified (UnitTests 411/411, Specs 30/30, Vitest 64/64; compose report smoke + Playwright generate flow CI-only). The core product T0–T14 is complete. **T16 (Budget Reallocation Simulator) is implemented** under its approved OpenSpec change and locally verified (UnitTests 428/428, Specs 34/34, pytest 43/43, Vitest 73/73; seeded optimize shifts Meta→Google per design §13.1; compose simulator smoke + Playwright flow CI-only). T15 (ELK) remains optional stretch. Compose Playwright KPI test is known-red/parked (2026-12-21) — CI is not claimed green.

## Overview

Agencies and in-house teams run campaigns across Google, Meta, and Amazon, each with its own API, field names, and currency conventions. AdPilot connects those accounts per organization (tenant), normalizes daily campaign metrics into one schema, and serves analytics, anomaly alerts, and AI-written reports on top — with tenant isolation enforced at two independent barriers so one organization's data can never surface in another's dashboard, cache, or AI report.

### Built today (T0–T14 + T16 simulator)

- **Modular monolith** — six .NET projects with a strict inward dependency rule, enforced by an architecture test that fails the build on a forbidden reference.
- **Schema + row-level security** — 17-table EF Core model, composite tenant foreign keys, and model-generated SQL Server RLS (FILTER + BLOCK predicates) over all 14 protected tables.
- **Dual-predicate Membership RLS (ADR-009)** — membership reads allow the session organization *or* user context (so login can find your organizations before a tenant exists); writes require organization context only, so a user can never insert themselves into another organization.
- **Authentication + organizations** — register, login, create-organization, `GET /me`; 15-minute JWT access tokens (HS256) carrying `org_id`/`role`, rotating refresh tokens stored hashed with reuse detection that revokes the token chain.
- **Tenant-context plumbing** — tenant identity comes only from validated token claims or explicit job scopes, never from request body/query/headers; EF Core global query filters, SaveChanges stamp/reject rules, a session-context connection interceptor (read-only, explicit NULL when absent, so pooled connections cannot leak tenants), and one guarded raw-SQL door (`TenantScopedSql`).
- **Roles, invitations, switching, audit (T4)** — full role→permission matrix (Owner/Admin/Analyst/Viewer) with an ungated-endpoint scan; hashed, expiring, single-use email invitations (Admin ceiling: only an Owner invites an Owner; v1 delivery stub returns the accept link to the inviter, token never logged); org switching with membership re-validation and denied attempts audited under the caller's org; refresh chains record the active organization and re-validate membership/role (role staleness bounded by the 15-minute access-token life); last-Owner protection; append-only audit log written in the same transaction as each security action (fail-closed).
- **Connectors, mocks, seed (T5)** — one `IChannelConnector` contract (pagination, cancellation, typed auth/rate-limit/transient errors) with three deterministic mock connectors emitting platform-native shapes (Google `cost_micros`, Meta spend + actions, Amazon cents/attributed sales); shared seeded generator (SHA-256 seed derivation, own PRNG, 6 campaigns × 60 days, weekend dip, the 3 seeded anomalies at pinned offsets plus must-not-alert controls); connect/disconnect endpoints (`adaccounts.write`, Admin+) with credentials stored only as AES-256-GCM ciphertext bound to the account row and never returned or logged; idempotent, production-guarded demo seed (Orgs A/B/C — metrics materialize via T6 sync, not direct seeding).
- **Ingestion + normalization (T6)** — pure per-channel normalizers (Google micros÷1,000,000, Amazon cents÷100, Meta spend string + purchase-action-only extraction, decimal money, ratios never stored); FX rate stamped per row (reporting = spend × rate; missing pair fails the sync visibly, never a silent 1); idempotent upsert on the natural key in one transaction per run (backfill twice = same rows, same values); raw payloads stored per page before normalization, replayable, purged after 30 days; manual sync queue (202, idempotent double-queue, `adaccounts.sync` Admin+) plus Worker 1-minute due-check tick (`Sync:TickMinutes`; due rule unchanged — never synced or last success >24h, so first sync lands within ~1 minute of connect/seed) with per-org tenant scopes, 60-day backfill, 3-day incremental overlap, bounded retry honouring `RetryAfter`, auth/decrypt failure marking the account Error with scheduled skip, and connection health (`lastSyncUtc` = last success) maintained. Seeded anomalies survive normalization with exact canonical values, pinned by tests for T10.
- **Analytics API + Redis cache (T7)** — five Viewer+ endpoints (overview with previous-period change, daily trend with channel split, channel breakdown, paged campaign table, campaign daily drill-down) over one pinned metric-definition module: reporting-currency sums via per-row stamped FX rates, ratios derived from summed values at read time (never stored/averaged), undefined ratios `null` not 0, zero-filled missing days with `hasData`, decimal-string JSON. Aggregation is raw SQL only through `TenantScopedSql` (injected organization predicate + RLS backstop); aggregates are cached in Redis under org+generation keys (cache is a tenant-isolation surface, G2), invalidated by generation increment on sync success and account connect/disconnect/purge, 15-minute TTL backstop, fail-open to the database when Redis is down, freshness (`lastSyncUtc`/`isStale` >36h) computed outside the cached payload. CSV export (FR-4.5) is explicitly deferred to the T9 table view.
- **Vue shell + dashboard (T8/T9)** — login/register/org switching with single-flight refresh, permission-driven navigation, same-origin serving (Vite proxy in dev, nginx in Compose, no CORS); dashboard KPI cards with previous-period change, ECharts trend (metric selector, split-by-channel, `hasData` gaps not zero dips), channel breakdown, server-sorted/paginated campaign table, campaign daily drill-down, minimal ad-accounts page (connect/sync/disconnect), stale-data banner, URL-query date-range state (7/30/60 + custom, ending yesterday UTC). Money stays a decimal string end to end: one sanctioned `decimalToChartNumber` conversion for chart geometry only, lint-banned everywhere else, tooltips/tables always format the exact API string.
- **Anomaly detector + alerts API (T10)** — pure decimal detector (ADR-007: trailing 14-day median/MAD, robust z-score, no ML) with three directional rules (spend spike up, CTR drop, conversions collapse) behind dual relative+z gates, Medium/High severity bands, org Sensitivity scaling the z gate, minimum-volume guards, plain-language explanations; post-sync evaluation over the full sync window + 14-day baseline shadow (composite hook with T7 cache invalidation, failures isolated) plus an hourly Worker safety-net sweep; dedupe unique key (org, campaign, metric, date) — re-sync updates Open alerts in place, never resurrects acknowledged/snoozed/dismissed, restatement clearing the condition auto-resolves with system actor; lifecycle API (`GET /anomalies` Viewer+, acknowledge/snooze/dismiss Analyst+ — first Analyst≠Viewer split), decimal-string observed/expected/score, lazy snooze expiry, audit fail-closed. Seeded acceptance pinned exactly: 3 High alerts (Org A Google Spend day 52, Org A Meta CTR day 55, Org B Amazon Conversions day 57), zero weekend/noise/paused alerts.
- **Vue alerts screen (T11)** — `/alerts` server-paged list (severity/status/metric/campaign+channel/date, observed vs expected, explanation verbatim) with status/severity URL filter state (default Open), lifecycle actions gated on `anomalies.write` (acknowledge one-click, snooze presets 1/3/7/30 days, dismiss with false-positive confirm; Viewer read-only — hiding is UX, API enforces), row-exit feedback from server responses only (no optimistic status), 409/404 problem + refetch, open-count nav badge (fetch on mount/org-switch/route/action, no polling, cleared on org switch, count in the link's accessible name), dashboard summary card (open/high counts + latest, hidden at zero). Decimal strings end to end: spend money in org reporting currency, CTR fraction as percent by string point-shift, conversions grouped decimal — no float formatting.
- **MCP tool server (T12)** — stateless Streamable HTTP `POST /mcp` on the official `ModelContextProtocol.AspNetCore` 2.5.0 SDK; dedicated report token (HS256, own `Mcp:SigningKey`, aud `mcp`, scope `read`, 10-minute, report-bound — a user JWT is rejected 401) with tenant/role taken from claims only, never tool arguments; four strictly read-only tools (`get_performance_summary`, `get_campaign_breakdown`, `list_anomalies`, `get_budget_recommendations` — the last gated by new `recommendations.read`, Analyst+, empty until T16) with per-role `tools/list` filtering, strict argument validation (unknown properties rejected, ≤366-day ranges, limit ≤50), decimal-string result envelopes with per-report `toolCallId` sequence and sanitized strings, fail-closed AuditLog row per authenticated call, and in-memory rate limits (60/min/org + 32/report). Minting arrived with T14 (Worker mint-at-claim, below).
- **AI service (T13)** — Python 3.12 FastAPI `POST /generate`: official MCP streamable-HTTP client with the report token as bearer (user JWT never reaches it, no DB access), deterministic fake LLM by default (scripted normal/invented/injection/9-call/tool-error plans, zero network/cost) with a config-gated OpenAI-compatible real provider (temperature 0, prompt `report-v1`, fixed sections), 8-tool-call cap (9th refused, SEC-9), tool output treated as untrusted data (SEC-10), and a Decimal-exact numeric validator — every figure must cite `[tc:N]` and match the cited tool result within half-a-unit tolerance, derived figures cite both inputs and recompute, recommendation ids must be returned ones; one repair regeneration, then Failed with violations (SEC-11). Concurrent reports share no mutable state (SEC-12); token/key never logged. Saving/viewing reports arrived with T14 (below).
- **Reports API + UI (T14, final core task)** — `POST /reports` queues (202, `reports.generate` Analyst+; prompt + date range only, tenant/actor from token), list/detail/export Viewer+ (`reports.read`), tool-call log Analyst+, cross-tenant identical 404, Markdown export verbatim + citation footer (PDF deferred per PRD cut order, `format=pdf` → 400). Generation is async (ADR-006): the Worker claims Queued reports per-org (conditional claim, 15-minute stale reclaim, 3-attempt bound), mints the 10-minute report token **at claim time** with the requester's current role (removed requester fails closed without minting; `Mcp:SigningKey` lives only on Worker + Mcp hosts, never the Api), calls the ai-service as sole client (150s timeout; transport failure requeues, validator Failed is terminal), and persists content/citations/tool-call rows (unique per-report citation sequence, SHA-256 result hash) + lifecycle audit atomically — failed reports retained immutable with reason/violations, retry is a new report. Vue reports list (status URL filter, generate form with presets, double-submit guard) + detail polling every 3s until terminal, sanitized markdown rendering (pinned `marked` + `DOMPurify` allowlist, `[tc:N]` citation linkify on text nodes, XSS payloads inert, figures verbatim), citations list, tool-call log, failed state, export download.
- **Cross-cutting** — Serilog structured JSON logs with correlation IDs, RFC 9457 problem details with stable error codes, health/readiness endpoints, OpenAPI in Development, Docker Compose stack, GitHub Actions CI with Testcontainers integration tests against real SQL Server.

- **Budget simulator (T16)** — channel-level what-if over 30/60/90-day history: per-channel response curves `R(s)=a·s^b` fitted in the ai-service (numpy log-linear OLS, outlier exclusion, exponent clamp with `saturation_not_observed`, sparse/no-data linear fallbacks, confidence grading) behind a service-token header (Api ↔ ai-service only); analytic marginal-equalization optimizer (recommended bounds 50%–150% of current, hard max 3× warned exploration, low-confidence channels never increased, cent-exact total). Api owns tenant data/validation/cache (T7 generation key, fail-open) and saved scenarios (`BudgetSimulationScenario`, RLS 15 FILTER / 30 BLOCK, immutable snapshot, accept/reject + audit, `simulations.read` Viewer+ / `simulations.save` Analyst+); Vue sliders in integer cents with total-lock redistribution, confidence/warnings always rendered, comparison chart with exact-string tooltips. Decimal-string money throughout; ai-service unavailable → 503, never a .NET fallback fit.

### Planned (not built yet)

| Capability | Task |
| --- | --- |
| ELK log aggregation profile | T15 (droppable) |

## Architecture

Dashed nodes are planned components that do not exist in code yet.

```mermaid
flowchart TB
    subgraph clients["Clients"]
        VUE["Vue 3 shell + dashboard (T8/T9)"]
        API_C["API consumers"]
    end

    subgraph hosts[".NET 10 hosts"]
        API["AdPilot.Api<br/>REST API :5000"]
        WORKER["AdPilot.Worker<br/>background jobs"]
        MCP["AdPilot.Mcp<br/>MCP server :5100<br/>(tools T12)"]
    end

    subgraph layers["Modular monolith layers"]
        APP["AdPilot.Application<br/>use cases, DTOs, interfaces"]
        DOM["AdPilot.Domain<br/>entities, invariants, no dependencies"]
        INFRA["AdPilot.Infrastructure<br/>EF Core, Dapper, Redis, connectors"]
    end

    subgraph data["Data"]
        SQL[("SQL Server 2022<br/>shared schema + RLS<br/>14 protected tables")]
        REDIS[("Redis<br/>aggregate cache, T7")]
    end

    subgraph external["External / planned"]
        ADS["Google / Meta / Amazon Ads<br/>mock connectors (T5)"]
        AI["Python FastAPI AI service<br/>(T13)"]
        ELK["ELK profile<br/>Elasticsearch, Logstash, Kibana<br/>(optional, unverified, T15)"]
    end

    VUE --> API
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
    WORKER -->|"sync"| ADS
    WORKER -->|"generate (report token)"| AI
    AI -->|"MCP tools, tenant-scoped token"| MCP
    API -.->|"JSON logs"| ELK
    WORKER -.->|"JSON logs"| ELK

    classDef planned stroke-dasharray: 5 5,fill:#f6f8fa,color:#57606a;
    class ELK planned;
```

Dependency rule: references point inward only — `Api`/`Worker`/`Mcp` → `Infrastructure` + `Application` → `Domain` → nothing. A unit test parses every project file and fails the build on a forbidden reference.

### Tenancy and security model

Isolation is defense-in-depth; either barrier alone failing does not expose another tenant's rows.

1. **Application barrier** — an ambient tenant context populated only from validated JWT claims (or an explicit per-organization job scope) drives EF Core global query filters over all 14 protected entities. SaveChanges stamps `OrganizationId` when empty and rejects mismatched, context-less, or cross-tenant writes before any SQL runs. Cross-tenant IDs return the same 404 as nonexistent ones. Production `IgnoreQueryFilters` is scan-enforced at zero call sites.
2. **Database barrier** — a connection interceptor sets read-only `SESSION_CONTEXT` (`OrganizationId`, `UserId`) on every connection, with explicit NULL when absent. SQL Server RLS FILTER predicates hide other tenants' rows even if a query forgets its predicate; BLOCK predicates reject cross-tenant inserts/updates. Membership uses the dual predicate described above (ADR-009).
3. **Authorization** — controllers declare permissions (e.g. `adaccounts.read`), never roles; a role→permission map resolves Viewer/Analyst/Admin/Owner. T4 completed the matrix for all current endpoints, with architecture scans failing the build on ungated endpoints or inline role checks.
4. **Raw SQL** — analytics reads (Dapper, from T7) go through one helper that requires a tenant context and injects the organization parameter itself; caller-supplied organization IDs are rejected, and architecture scans confine raw SQL to an allow-list.

Known limits are documented honestly in the specs: session context is application-asserted, so the barriers stop forgotten predicates and cross-tenant IDs, not a compromised application or a leaked migrator login. The two-login model keeps the app login DML-only (audit log insert/select only); migrations run as a separate owner login.

## Tech stack

| Area | Technology | Status |
| --- | --- | --- |
| API / Worker / MCP hosts | C# on .NET 10, ASP.NET Core | Built |
| Data access | EF Core (commands), Dapper (analytics reads) | Built (T7 aggregation via TenantScopedSql) |
| Database | SQL Server 2022, shared-schema multi-tenancy + RLS | Built, CI-verified |
| Cache | Redis | Built (T7 aggregate cache, fail-open) |
| Auth | JWT HS256 access tokens, rotating hashed refresh tokens, PBKDF2 password hashing | Built |
| Logging | Serilog structured JSON, correlation IDs | Built |
| Frontend | Vue 3 + TypeScript + Vite + Pinia + Vue Router, custom CSS tokens | Shell built (T8); pages T9/T11/T14 |
| AI service | Python FastAPI, MCP client, LLM adapter, number validator | Implemented (T13), locally verified |
| Log aggregation | Elasticsearch / Logstash / Kibana (Compose profile) | Planned, unverified (T15) |
| Tests | xunit v3, Reqnroll BDD, Testcontainers (real SQL Server) | Built, run in CI |
| CI/CD | GitHub Actions: build, unit/BDD/integration tests, compose smoke | Built, green |
| Spec workflow | OpenSpec — proposal before code, one change per task | In use since T2 |

## Repository layout

```
docs/                           PRD + engineering pack (source of truth)
openspec/
  specs/                        baseline specs: foundation, identity,
                                tenancy-rls, tenant-context
  changes/                      active change proposals
  changes/archive/              completed changes (T2, T3); T4–T7 active
src/
  AdPilot.Domain/               entities/invariants; no dependencies
  AdPilot.Application/          use cases, DTOs, interfaces
  AdPilot.Infrastructure/       EF Core, Dapper, Redis, connectors
  AdPilot.Api/                  HTTP API host (port 5000)
  AdPilot.Worker/               background jobs host
  AdPilot.Mcp/                  MCP server host (port 5100)
tests/
  AdPilot.UnitTests/            unit + architecture tests
  AdPilot.IntegrationTests/     Testcontainers integration tests
  AdPilot.Specs/                Reqnroll BDD scenarios
deploy/                         docker-compose.yml, Dockerfiles,
                                SQL login/migration scripts, ELK profile
```

## Getting started

### Prerequisites

- Docker + Docker Compose (SQL Server 2022 needs ~2 GB RAM)
- .NET SDK 10.0.x for local development (pinned in `global.json`)

### Run the full stack

```bash
cp deploy/.env.example deploy/.env   # set a local MSSQL_SA_PASSWORD
docker compose -f deploy/docker-compose.yml up --build
```

| Service | URL / port |
| --- | --- |
| API health (live) | http://localhost:5000/api/v1/health/live |
| API readiness (SQL Server + Redis) | http://localhost:5000/api/v1/health/ready |
| MCP health | http://localhost:5100/health/live |
| Web shell (Vue SPA, same-origin API proxy) | http://localhost:8080 |
| SQL Server | localhost:1433 |
| Redis | localhost:6379 |

Optional ELK profile (unverified, full wiring is T15):

```bash
docker compose -f deploy/docker-compose.yml --profile elk up
```

Every response carries an `X-Correlation-Id` (echoed if you send one); logs are structured JSON with service name and correlation ID. OpenAPI is served in Development at `/openapi/v1.json`.

Demo seed (optional, Development only): set `ADPILOT_SEED_ENABLED=true` in `deploy/.env` (or run the Api with `--seed`) to create Orgs A/B/C with known dev-only password `AdPilot!Demo2026` (e.g. `a-owner@adpilot.local`) and connected mock ad accounts. The seeder is idempotent and refuses to run outside Development without an explicit override; campaign/metric rows arrive when the Worker syncs the seeded accounts (1-minute due-check tick, or queue a manual sync), not from the seed itself.

Auth secrets: `Auth:SigningKey` (≥ 32 characters) comes from environment/user-secrets (`Auth__SigningKey`, see `deploy/.env.example`) and is never committed. Outside Development the API fails fast without it; in Development an ephemeral per-process key is generated if unset. Ad-account credentials are encrypted at rest with AES-256-GCM; the key (`ADPILOT_CREDENTIAL_ENCRYPTION_KEY`, base64 32 bytes, shared by Api and Worker) follows the same fail-fast/ephemeral-Development rule. No secrets are committed anywhere in this repo; local credentials live in the git-ignored `deploy/.env`.

### Run the API without Docker

Readiness will correctly report 503 naming the missing dependencies:

```bash
dotnet run --project src/AdPilot.Api
curl -i http://localhost:5000/api/v1/health/live
curl -i http://localhost:5000/api/v1/health/ready
```

## Web shell + dashboard (T8/T9)

`web/` is Vue 3 + TypeScript + Vite + Pinia + Vue Router, custom CSS
design tokens (light/dark), no component library. The browser always
calls the API same-origin under `/api/v1`: Vite dev proxy locally,
nginx reverse proxy in Compose (host port 8080) — no CORS anywhere.
Access token is memory-only; refresh token lives in `sessionStorage`
with single-flight refresh (rotation + reuse-revocation server-side).

```bash
cd web
npm ci
npm run dev        # http://localhost:5173, proxies /api -> localhost:5000
npm test           # Vitest + MSW (client logic only)
npm run build      # vue-tsc + vite build
```

ECharts is modular-imported and lazy-loaded with the dashboard
routes only: the main bundle stays ~115 kB (44 kB gzip); chart
chunks (~370 kB gzip total) load on first dashboard/campaign-detail
visit, never on login/shell.

## Development

```bash
dotnet build adpilot.sln -warnaserror
dotnet test tests/AdPilot.UnitTests        # incl. architecture + tenancy scans
dotnet test tests/AdPilot.Specs            # Reqnroll BDD scenarios
dotnet test tests/AdPilot.IntegrationTests # Testcontainers; needs Docker
```

Package versions are pinned centrally in `Directory.Packages.props`; nullable reference types and warnings-as-errors are on for every project.

**Spec-driven workflow:** development from T2 onward uses [OpenSpec](openspec/project.md) — proposal, design, and tasks are reviewed and approved before any code, one change per backlog task, and `openspec validate --all` must pass before committing. Baseline specs in [`openspec/specs/`](openspec/specs/) describe what the code actually does today, including honestly labelled unverified behaviour.

**CI:** GitHub Actions restores, builds with warnings as errors, runs unit + BDD + Testcontainers integration tests (real SQL Server, so RLS enforcement is proven, not assumed), validates the Compose file, and runs a compose-smoke job that builds the Dockerfiles, brings the stack up, and requires API readiness to report SQL Server + Redis healthy. Test counts are published to each run's step summary.

## Verification status

| Claim | Status | Evidence |
| --- | --- | --- |
| Build, unit tests, BDD specs | ✅ Verified | CI + local: build 0 warnings/errors; UnitTests 304/304, Specs 23/23 locally (2026-12-20, T7) |
| Migration applies to real SQL Server | ✅ CI-verified | [Run 50643723645](https://github.com/Saumojit30/adPilot/actions/runs/50643723645), commit `11f8e86` |
| RLS enforcement incl. dual-predicate Membership | ✅ CI-verified | Testcontainers integration step, same run |
| Pooled-connection tenant leak, `IgnoreQueryFilters` backstop, session-context read-only | ✅ CI-verified | Testcontainers integration step, same run |
| `docker compose up` end-to-end + readiness | ✅ CI-verified | compose-smoke job, same run |
| T4/T5 runtime (accept-under-RLS, audit grant, races, seed on SQL Server) | ✅ CI-verified | [Run 50648709822](https://github.com/Saumojit30/adPilot/actions/runs/50648709822), commit `96617da` |
| T6 upsert/claim/index under RLS, concurrent queue, migration, audit grant, worker loop | ✅ CI-verified | Run 50658275939 |
| T7 SQL aggregation values, RLS + warm-cache isolation, index migration, real Redis invalidation/TTL/fail-open | ✅ CI-verified | Run 50660377935 |
| T8/T9 web shell + dashboard (Vitest/MSW client logic, build) | ✅ Locally verified | Vitest 33/33, lint/typecheck/build clean (2026-12-21, T9) |
| T10 detector + seeded acceptance + alerts API (SQLite substitute) | ✅ Locally verified | UnitTests 340/340, Specs 26/26 (2026-12-21, T10); dedupe-under-RLS/concurrent evaluation/migration on SQL Server pending CI |
| T11 alerts screen (Vitest/MSW client logic, build) | ✅ Locally verified | Vitest 52/52, lint/typecheck/build clean (2026-12-21, T11); Playwright seeded-alerts smoke CI-only, unverified until green |
| T12 MCP server (SEC-1–SEC-8 unit/host, fake stores) | ✅ Locally verified | UnitTests 390/390, Specs 26/26 (2026-12-21, T12); SEC-2 RLS Testcontainers + compose MCP smoke CI-only, unverified until green |
| T13 AI service (SEC-9–SEC-12, validator matrix, fake MCP/LLM) | ✅ Locally verified | pytest 28/28 (2026-12-21, T13); compose generate smoke + CI ai job CI-only, unverified until green |
| Compose nginx serving + Playwright real-stack smoke (login/switch, seeded KPIs, drill-down) | ❌ CI failed, fix pending CI | [Run 50667019942](https://github.com/Saumojit30/adPilot/actions/runs/50667019942): build+web green, compose-smoke Api never ready (seed-on-startup fatal after migration timeout); bounded-retry fix local, unverified until next CI run |
| T14 reports API + UI + generation worker (SQLite substitute + Vitest/MSW) | ✅ Locally verified | UnitTests 411/411, Specs 30/30, Vitest 64/64, lint/typecheck/build clean (2026-12-21, T14); RLS/unique-sequence/claim-concurrency Testcontainers + compose report smoke + Playwright generate flow CI-only, unverified until green |
| T16 budget simulator (fake ai client + pytest + Vitest) | ✅ Locally verified | UnitTests 428/428, Specs 34/34, pytest 43/43, Vitest 73/73, lint/typecheck/build clean (2026-12-21, T16); scenario RLS/migration/Redis-generation Testcontainers + compose simulator smoke + Playwright flow CI-only, unverified until green |
| ELK profile | ⚠️ Unverified | Full wiring is T15 |

Local identity/tenant API tests run against EF Core SQLite in-memory as a substitute database: they prove endpoint, token, and filter logic only, and prove nothing about SQL Server RLS — that proof comes from the CI Testcontainers suite.

## Roadmap

| Task | Scope | Status |
| --- | --- | --- |
| T0 | Repo scaffold, Compose, health, CI | ✅ Done |
| T1 | Schema migrations + row-level security | ✅ Done |
| T2 | Register, login, refresh, create organization | ✅ Done, archived |
| T3 | Tenant context, EF filter, session context | ✅ Done, archived |
| T4 | Roles, invitations, switch organization, audit | ✅ Implemented, CI-verified, awaiting archive |
| T5 | Connector interface, mock connectors, seed generator | ✅ Implemented, CI-verified, awaiting archive |
| T6 | Normalizer, idempotent upsert, SyncRun, worker job | ✅ Implemented, CI-verified, awaiting archive |
| T7 | Analytics API with Redis cache | ✅ Implemented, CI-verified, awaiting archive |
| T8 | Vue shell: login, org switch, guards, API client | ⚠️ Implemented, locally verified; compose/Playwright CI failed (run 50667019942), fix pending CI |
| T9 | Vue dashboard pages | ⚠️ Implemented, locally verified; Playwright CI pending (blocked by same compose failure) |
| T10 | Anomaly detector + alerts API | ⚠️ Implemented, locally verified; CI pending |
| T11 | Vue alerts screen | ⚠️ Implemented, locally verified; Playwright CI pending |
| T12 | MCP server: tools, token validation, security tests | ⚠️ Implemented, locally verified; CI pending |
| T13 | AI service: MCP client, LLM adapter, validator | ⚠️ Implemented, locally verified; CI pending |
| T14 | Reports API + UI | ⚠️ Implemented, locally verified; CI pending (final core task) |
| T15 | Structured logging checks + ELK profile | Planned (droppable) |
| T16 | Budget Reallocation Simulator | ⚠️ Implemented, locally verified; CI pending |

## Documentation

- [Product requirements](docs/prd.md) — problem, users, functional/non-functional requirements
- [Architecture](docs/architecture.md) — structure, cross-cutting design, ADRs (incl. ADR-009 dual-predicate Membership)
- [Data model](docs/data-model.md) — tables, tenancy enforcement in SQL
- [API contract](docs/api-contract.md) — endpoints the frontend will call
- [MCP design](docs/mcp-design.md) — how the AI reads data safely
- [Task backlog](docs/task-backlog.md) — T0–T16 with acceptance criteria
- [OpenSpec baseline specs](openspec/specs/) — foundation, identity, tenancy-rls, tenant-context
- [Project conventions](openspec/project.md) — workflow, environment constraints, verification honesty rules

Requirement IDs (FR/NFR/US/SEC/ADR) cited in code, tests, and proposals refer to these documents, which are the source of truth.
