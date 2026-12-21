# T12 — MCP server: read-only tools, report-token validation

Status: APPROVED 2026-12-21 — all six design §10
recommendations approved by the user; implementation in
progress. Backlog task T12 in
`docs/task-backlog.md` (depends on T7, T10; FR-6.1, FR-6.2;
done when "SEC-1 to SEC-8 pass"). T0–T11 implemented;
T4–T11 archiving remains out of scope. One change per task
(user instruction 2026-12-20).

## Why

T13's AI service must read tenant data only through MCP tools
(FR-6.2, NFR-3, G2) — the model is an untrusted caller and
the MCP server, never the prompt, decides what is allowed
(`docs/mcp-design.md`). Today `AdPilot.Mcp` is the T0 minimal
host: `/health/live` only, no tools, no auth, no DI beyond
health checks. T7 (analytics service, decimal-string DTOs,
org-scoped cache) and T10 (anomaly list use case) provide
the exact queries the tools wrap, so dashboard and AI can
never disagree. T12 is flagged with T3 as carrying the most
risk in the backlog — it is the second tenant boundary.

Facts verified in-repo that shape the scope:

- **Docs conflict on the token**: `docs/prd.md` §8 preview
  says the API "forwards" the user's JWT to the AI service;
  `docs/mcp-design.md` and `docs/architecture.md` (ADR-003,
  AI report workflow) supersede it: the API mints a
  short-lived **report token** (audience `mcp`, 10 minutes,
  bound to one report id) and "the user's own access token
  is never forwarded". SEC-6 (audience `api` → 401) only
  makes sense under the report-token design. Decision 2.
- **No report-token minting exists**: `JwtTokenService`
  mints only user access tokens (aud `adpilot-api`, claims
  `sub`/`org_id`/`role`). T12 must build mint + validate;
  the public endpoint that triggers minting arrives with
  reports in T14, so T12 minting is an internal service
  exercised by tests and the CI smoke.
- **`get_budget_recommendations` has no producer**: the
  `Recommendation` entity/table exist from T1 (RLS-protected,
  composite tenant FK) but nothing writes rows until T16.
  The tool can still ship read-only over the table (empty
  result today), which SEC-3/SEC-4 need. Decision 3.
- **Permission catalogue gap**: no `recommendations.read`
  permission exists; api-contract lists
  `GET /recommendations` as Viewer but mcp-design gates the
  tool at Analyst. Decision 3 records the divergence.
- **Audit vocabulary pre-reserved**: `AuditActions.
  ReportToolCalled` (`report.tool_called`) was reserved in
  T4 for T12. No denied-call action exists yet.
- **SDK verified**: official `ModelContextProtocol.
  AspNetCore` is on NuGet, latest stable **2.5.0**,
  targeting net10.0 (checked 2026-12-21) — ADR-003's
  "verify package names and versions when scaffolding" is
  satisfiable. Decision 5.
- **Compose/CI**: `mcp` service already runs in compose
  (port 5100, SQL + Redis env) and CI curls
  `/health/live`; no signing-key env is passed to it yet.

## What changes

Per `docs/mcp-design.md` (tool catalogue, envelope, threat
model, SEC-1–SEC-8), ADR-003 (C# SDK, Streamable HTTP,
bearer auth, stdio rejected), FR-6.1/6.2, FR-6.6 (rate limit
+ logging, priority S but cheap here), NFR-3, NFR-8
(correlation id into MCP):

- **Transport + host wiring**: Streamable HTTP at `/mcp` in
  the existing Mcp host; persistence, tenancy, analytics,
  anomalies, membership-access (audit) registrations mirroring
  the Worker composition; `/health/live` unchanged.
- **Report-token auth**: HS256 JWT, issuer `adpilot`,
  audience `mcp`, claims `sub`/`org_id`/`role`/`report_id`/
  `scope=read`, 10-minute expiry. Validation fails closed:
  wrong audience/signature/expiry, missing or unparseable
  org/role/report claims → 401, no query runs. Claims —
  never tool arguments — establish the tenant scope
  (`ITenantScope.BeginOrganization(org, user, role)`), so
  EF filter + SESSION_CONTEXT RLS apply exactly as in the
  Api/Worker.
- **Four read-only tools** wrapping existing services:
  `get_performance_summary` (T7 overview),
  `get_campaign_breakdown` (T7 campaigns),
  `list_anomalies` (T10 list), `get_budget_recommendations`
  (read over `Recommendation`, Analyst+). Strict input
  schemas (`additionalProperties: false`, no tenant field),
  server-side unknown-argument rejection, 366-day range cap,
  row caps, decimal-string outputs, common result envelope
  with `toolCallId`/`asOfUtc`/`currency`/`range`/`rowCount`/
  `truncated`, string sanitization (control characters
  stripped, length caps) for campaign names/explanations.
- **Per-tool authorization**: tool list filtered by the
  token's role permissions; permission re-checked on every
  call; denied calls audited (SEC-3, SEC-4).
- **Audit + rate limit**: every authenticated call writes an
  AuditLog row (`report.tool_called`, denied variant for
  refusals) with tool, report id, sanitized arguments,
  row count, latency, outcome — never result payloads or
  tokens. Per-organization rate limit with structured
  refusal. Correlation id flows into logs/audit (NFR-8).
- **Tests**: SEC-1–SEC-8 as written (integration against
  real SQL Server in CI; SQLite/fake-store unit coverage
  locally, honestly labelled), architecture scans (no tool
  argument named tenant/org/user/role; no raw SQL in Mcp;
  no credential fields in tool outputs), compose-smoke MCP
  tool call with a minted seeded report token.

## Scope out

- T13 AI service / LLM / validator (SEC-9–SEC-12), T14
  reports API/UI and the public minting endpoint, T16
  recommendation generation and accept/reject.
- Write tools of any kind; `get_daily_trend` (Phase 2 per
  mcp-design); MCP resources/prompts/sampling; OAuth
  discovery endpoints (bearer report token only in v1).
- RS256/asymmetric keys (HS256 shared-key, revisit with
  T12's own decision record; T2 deferred RS256 to here —
  decision 2 addresses it explicitly).
- Archiving T4–T11.

## Forbidden

Tenant/user/role from tool arguments (rejected, not
ignored — SEC-1); bypassing `Permissions` with ad-hoc role
checks in tools; free-form SQL tool or raw SQL in the Mcp
project; credential/secret fields in any tool output;
forwarding or accepting the user access token (aud
`adpilot-api` must 401); float money/ratios in outputs
(decimal strings end to end); unaudited data egress;
weakening SEC-1–SEC-8 to make them pass.
