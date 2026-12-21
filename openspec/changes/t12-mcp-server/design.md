# T12 design — MCP server

## 1. Ground truth (verified in-repo 2026-12-21)

- `src/AdPilot.Mcp`: T0 minimal host — Serilog compact JSON,
  `CorrelationIdMiddleware`, `/health/live`, project refs
  Infrastructure + Application (dependency rule already
  satisfied). No auth, no tenancy, no persistence DI.
  `appsettings.json` carries SqlServer + Redis connection
  strings only; compose passes the same two, **no signing
  key** — compose/CI env must gain one (decision 2).
- Auth today (T2): HS256, issuer `adpilot`, audience
  `adpilot-api`, claims `sub`/`jti` (+ `org_id`/`role` when
  an org is active), 15-minute access tokens,
  `Auth:SigningKey` config with fail-fast outside
  Development and an ephemeral dev key. Api validates
  issuer/audience/signature/lifetime via JwtBearer.
- Tenancy (T3): `AmbientTenantContext` (AsyncLocal),
  `ITenantScope.BeginOrganization(orgId, userId, role)`;
  EF global filter + SESSION_CONTEXT interceptor read the
  ambient state; unparseable claims fail closed in the Api
  tenant middleware. The Mcp host reuses the same ambient
  scope per tool call — no second tenant mechanism.
- Permissions: static role→permission map, `IsGranted(role,
  permission)`, controllers declare permissions never roles.
  `analytics.read`/`anomalies.read` Viewer+,
  `anomalies.write` Analyst+. No `recommendations.*`.
- Services to wrap, all tenant-from-context and
  decimal-string out: `AnalyticsService.GetOverviewAsync`
  (totals + byChannel + previous-period change + currency
  + freshness), `GetCampaignsAsync` (channel/status/search
  filters, sort whitelist incl. spend/conversions/roas/cpa,
  paging, null-ratios-last), `ListAnomalies` (status/
  severity/from/to/campaign filters, paged, metricDate
  desc, decimal-string observed/expected/score).
  `Recommendation` entity exists; no store/use case reads
  it yet.
- Audit: `IAuditWriter` single door, same-transaction
  fail-closed for mutations; `report.tool_called` reserved
  in T4. AuditLog is RLS-protected; actor user id nullable.
- Docs: mcp-design tool catalogue (4 tools, envelope,
  schemas with `additionalProperties: false`), threat
  table, SEC-1–SEC-12 (T12 owns SEC-1–SEC-8); ADR-003
  Streamable HTTP + official C# SDK, stdio rejected for
  lack of per-request auth. PRD §8's "forwards the user
  JWT" is superseded by mcp-design/architecture (proposal).
- SDK: `ModelContextProtocol.AspNetCore` **2.5.0** latest
  stable on NuGet, net10.0 target verified 2026-12-21.
  Central package pinning in `Directory.Packages.props`
  applies. SDK surface for per-request tool-list filtering
  and unknown-argument behaviour must be verified during
  implementation (§11); the design does not assume either.

## 2. Transport and host

Streamable HTTP at `POST /mcp` (ADR-003), bearer report
token on every request, `/health/live` anonymous and
unchanged. **Stateless mode** (decision 1): no MCP session
carries tenant state between requests; every request
re-validates the token and re-establishes the tenant scope,
so a leaked session id grants nothing and the host scales
horizontally. DI mirrors Worker: tenancy, persistence,
analytics (cache included — tool reads share the org-scoped
cache and its invalidation), anomalies, membership access
(audit). No connectors/ingestion: the Mcp host cannot sync,
connect, or decrypt credentials — it has no code path to
them and no credential-encryption key in its environment.

## 3. Report token: mint and validate

Claims: `iss=adpilot`, `aud=mcp`, `sub`=user id,
`org_id`, `role`, `report_id`, `scope=read`, `jti`,
`iat`/`nbf`/`exp` = 10 minutes. HS256.

- **Minting** is an internal Application/Infrastructure
  service (`IReportTokenService`) in T12, called by tests
  and the CI smoke; T14's `POST /reports` becomes the
  production caller. No HTTP endpoint mints tokens in T12.
- **Validation** in the Mcp host before any tool dispatch:
  signature, issuer, audience exactly `mcp`, lifetime with
  ≤60s clock skew, `scope=read`, and `sub`/`org_id`/`role`/
  `report_id` present and parseable (role a known `Role`).
  Any failure → 401, structured log, **no query, no audit
  row** (no trusted org to attribute it to). A user access
  token (aud `adpilot-api`) fails here — SEC-6.
- Role in the token is a snapshot at mint time; the
  10-minute life bounds staleness (same trade as ADR-005's
  15-minute access token). Membership is not re-checked per
  call in v1; recorded as a known bound, revisit if report
  tokens ever live longer.
- Signing key: decision 2 (dedicated `Mcp:SigningKey`
  recommended, shared only Api↔Mcp, fail-fast outside
  Development, ephemeral dev key with loud warning —
  mirroring `Auth:SigningKey` handling).

## 4. Tenant and permission enforcement per call

1. Validate token (§3) → `(orgId, userId, role, reportId)`.
2. `tools/list`: only tools whose permission
   `Permissions.IsGranted(role, …)` allows (SEC-3).
3. `tools/call`: permission re-checked regardless of list
   visibility (SEC-4); unknown tool name → structured
   error, audited as denied.
4. Arguments validated against the tool schema server-side:
   unknown properties rejected (SEC-1 — an `organizationId`
   argument is an error, never silently ignored, so a
   manipulated model learns nothing and queries nothing);
   types, enums, ranges per §5.
5. `BeginOrganization(orgId, userId, role)` ambient scope
   for the duration of the call; services read tenant only
   from context; EF filter + RLS SESSION_CONTEXT apply.
   Cross-tenant rows are unreachable by construction
   (SEC-2), and any id-bearing argument that names another
   tenant's row behaves identically to nonexistent.
6. Rate limit (§7), execute, shape envelope (§6), audit
   (§7). Scope disposed in `finally`; AsyncLocal never
   leaks into the next request.

## 5. Tool catalogue

All tools read-only, `additionalProperties: false`, dates
`yyyy-MM-dd`, `dateFrom ≤ dateTo`, range ≤ 366 days
(SEC-7), enums lowercase on the wire.

| Tool | Permission | Arguments | Wraps |
|---|---|---|---|
| `get_performance_summary` | `analytics.read` | `dateFrom`, `dateTo`, `compareToPrevious` (bool, default true) | `GetOverviewAsync` |
| `get_campaign_breakdown` | `analytics.read` | `dateFrom`, `dateTo`, `channel?` ∈ google/meta/amazon, `sortBy` ∈ spend/conversions/roas/cpa (default spend), `limit` 1–50 (default 10) | `GetCampaignsAsync` page 1 |
| `list_anomalies` | `anomalies.read` | `dateFrom`, `dateTo`, `severity?` ∈ low/medium/high, `status?` ∈ open/acknowledged/snoozed/dismissed (default open), `limit` 1–50 (default 20) | `ListAnomalies` page 1 |
| `get_budget_recommendations` | `recommendations.read` (new, Analyst+) | `status?` ∈ pending/accepted/rejected (default pending), `limit` 1–50 (default 20) | new read store over `Recommendation` |

Pinned semantics:

- `limit` above 50 is a validation error, not a silent cap
  (SEC-8 allows either; rejecting is louder and matches
  SEC-1's philosophy). `truncated=true` when total > rows
  returned.
- `sortBy` direction is "best first": spend/conversions/
  roas descending, cpa ascending; null ratios last
  (T7 rule). No client-chosen direction in v1.
- `compareToPrevious=false` omits previous/change fields
  from the summary data; the underlying overview query is
  unchanged (dashboard parity).
- `list_anomalies` date range filters on `metricDate`
  (T10 list semantics); snoozed-expired rows surface per
  T10 lazy expiry.
- `get_budget_recommendations` returns id, from/to channel,
  amount + expected impact range as decimal strings,
  reason (sanitized), status. Empty until T16 writes rows;
  the tool, permission, and SEC-3/SEC-4 behaviour ship now
  (decision 3).
- No search/free-text argument anywhere (campaign search
  stays dashboard-only; a model-supplied string is an
  injection surface with no report use case).

## 6. Result envelope, shaping, sanitization

Every successful call returns the mcp-design envelope:
`toolCallId` (per-report sequence assigned server-side,
starting at 1 — T13 citations `[tc:n]` depend on it),
`asOfUtc`, `currency` (org reporting currency; for
anomalies/recommendations too, so amounts are never
unitless), `range` (null for recommendations), `rowCount`,
`truncated`, `data`. Money/ratios are the services'
decimal strings verbatim; undefined ratios stay `null`,
never 0. Campaign names, ad-account names, anomaly
explanations, recommendation reasons: control characters
stripped, capped at 200 chars (SEC-10's server half; the
report-side half is T13). No credential, token, email, or
user-id fields in any output. Errors are structured MCP
tool errors with a stable `code` (`mcp.invalid_arguments`,
`mcp.permission_denied`, `mcp.rate_limited`,
`mcp.tool_error`) and a message safe to show the model —
no stack traces, SQL, or cross-tenant existence hints.

## 7. Audit and rate limiting

- One AuditLog row per authenticated call, success, denied,
  invalid-arguments, and tool-error alike:
  `report.tool_called` / `report.tool_denied` (new action),
  actor = token `sub`, target = tool name, detail =
  `{reportId, toolCallId, arguments (sanitized, as
  validated), rowCount, latencyMs, outcome}`. Result
  payloads and tokens never logged. Audit write failure
  fails the call — no unaudited data egress (decision 6).
  Unauthenticated requests (401) get structured logs only.
- Rate limit per organization (FR-6.6): token bucket,
  60 calls/minute default, config `Mcp:RateLimitPerMinute`;
  refusal is `mcp.rate_limited`, audited as denied. The
  8-calls-per-report budget is T13 orchestration (SEC-9);
  T12 additionally caps calls per `report_id` at 32 as a
  backstop against a looping client. In-memory buckets in
  v1 (single Mcp instance in compose; Redis-backed limiter
  recorded as the scale-out path, decision 6).

## 8. Configuration and compose

`Mcp:SigningKey` (decision 2), `Mcp:RateLimitPerMinute`,
existing SqlServer/Redis strings. Compose `mcp` service
gains the signing-key env passthrough (CI-only value in
the workflow, never committed); `.env.example` documents
it. Port 5100 stays published for local debugging only,
as today. Readiness: `/health/live` unchanged; no
`/health/ready` in T12 (tool calls fail structured if SQL
is down; recorded, not silently assumed).

## 9. Tests

- **SEC-1–SEC-8** as named scenarios: unit/host tests with
  fake stores + SQLite substitute locally; integration
  tests against real SQL Server (Testcontainers, CI) for
  SEC-2 cross-tenant and RLS backstop. Written before the
  tools they pin, per mcp-design.
- Token validation matrix: expired, wrong audience
  (user token), bad signature, missing/unparseable claims,
  unknown role, `scope` absent/not read → all 401, no
  store call (asserted via fake).
- Envelope/shaping golden tests per tool from seeded-shaped
  fixtures; decimal strings byte-identical to service DTOs;
  sanitization (control chars, >200 chars); `truncated`
  and row caps; sort directions; compareToPrevious=false.
- Architecture scans: no tool input property named
  organization/tenant/user/role (synthetic-violation
  proof); no raw SQL/Dapper in Mcp project; tool output
  types contain no credential-named fields; Mcp references
  stay Infrastructure + Application.
- Compose-smoke: mint a report token for the seeded Org A
  owner (CI-only key), `tools/list` shows 4 tools,
  `get_performance_summary` over the seeded range returns
  non-zero spend in the envelope, Viewer-role token list
  omits `get_budget_recommendations`. CI-only until green.

## 10. Decisions — RESOLVED 2026-12-21 (all recommendations approved)

1. **Transport** — Streamable HTTP, stateless, `POST /mcp`
   (ADR-003) vs stateful sessions vs stdio. Stateless
   recommended: per-request auth, no session tenant state.
2. **Token** — dedicated report token (aud `mcp`, 10 min,
   report-bound) with its own `Mcp:SigningKey` HS256 vs
   reusing `Auth:SigningKey` vs forwarding the user JWT
   (PRD §8, superseded) vs API keys. Dedicated key
   recommended: Mcp compromise cannot mint user tokens;
   RS256 deferred again with reason recorded (single
   issuer/verifier pair inside one trust boundary).
3. **Tool set** — all 4 catalogue tools now, with
   `get_budget_recommendations` read-only over the empty
   table + new `recommendations.read` Analyst+ permission
   vs shipping 3 and deferring the 4th to T16. All-4
   recommended: FR-6.1 names four tools and SEC-3/SEC-4
   need the Analyst-only tool to exist.
4. **Write surface** — strictly read-only v1 (no ack/
   dismiss/sync/connect tools) vs adding anomaly ack.
   Read-only recommended (NFR-3, threat model).
5. **SDK** — official `ModelContextProtocol.AspNetCore`
   2.5.0 pinned centrally vs hand-rolled JSON-RPC.
   SDK recommended (ADR-003); implementation must verify
   per-request tool filtering + unknown-arg rejection and
   wrap/override where the SDK is lenient (§11).
6. **Audit + limits** — AuditLog row per authenticated
   call, fail-closed on audit failure, in-memory per-org
   60/min + 32/report cap vs structured-log-only audit vs
   Redis limiter now. Fail-closed AuditLog recommended:
   `report.tool_called` was reserved for exactly this and
   FR-6.6 asks for logged calls; Redis limiter deferred
   until Mcp scales past one instance.

## 11. Risks / verify during implementation

- SDK 2.5.0 API shape (tool registration, per-request
  context access to `HttpContext`/claims, stateless mode
  flag, error mapping) — verify against the package, not
  memory; if tool-list filtering per role is not supported
  natively, filter via a custom tool collection per
  request. Stop and report if the SDK forces stateful
  sessions or lenient argument binding that cannot be
  tightened server-side.
- `toolCallId` sequencing per report under concurrent
  calls: atomic counter keyed by `report_id` with expiry;
  duplicates would break T13 citations.
- Analytics cache shared with Api: tool reads populate the
  same org-scoped cache — intended (parity), generation
  invalidation already covers sync writes.
- Clock skew between Api (mint) and Mcp (validate) in
  compose: same host clock; 60s skew allowance pinned.

## 12. Verification record

Implemented 2026-12-21. Build 0 warnings / 0 errors
(`-warnaserror`, full solution). UnitTests 390/390 (34 new
MCP tests + 4 permission-matrix rows), Specs 26/26,
IntegrationTests 1 passed / 49 skipped locally (Docker
absent; includes new SEC-2 RLS test, CI-only).
`openspec validate --all` green (see commit).

SDK verification (design §11): ModelContextProtocol.
AspNetCore 2.5.0 restored and probed; stateless is the
default session mode, `ConfigureSessionOptions` runs per
request in stateless mode and installs ListTools/CallTool
handlers filtered by the token role, and an empty tool
collection routes every call (incl. denied/unknown) to our
dispatcher. Host tests over raw JSON-RPC prove: no token
401, user-audience token 401 (SEC-6), Owner lists 4 /
Viewer lists 3 (SEC-3), summary envelope spend, extra
`organizationId` argument rejected through the transport
(SEC-1), Viewer direct call denied (SEC-4). No design
assumption broke; no stop-and-report needed.

SEC evidence local: SEC-1/3/4/5/6/7/8 unit+host named
tests, SEC-2 dispatcher-level with tenant-aware fake
stores; SEC-2 RLS backstop + audit-row-in-Org-A as
Testcontainers integration test (skipped locally, CI).
Audit fail-closed, rate limit + 32/report cap, golden
envelopes, sanitization, architecture scans with
synthetic-violation proofs all covered locally.

Deviations: (1) `AddAdPilotMcp` not registered in Api
yet — no minting endpoint until T14, and eager fail-fast
would break Api startup without an Mcp key; T14 registers
it. (2) Anomalies registration gained
`registerSyncHook: false` for Mcp (composite sync hook
needs ingestion's ISyncStore, which Mcp must not pull in).
(3) Token lifetime judged by injected TimeProvider via
LifetimeValidator, not wall clock. (4) Host-test factory
sets Mcp__SigningKey via environment because eager
startup binding precedes WebApplicationFactory app-config.

UNVERIFIED until CI: compose-smoke MCP step
(deploy/ci/mcp-smoke.py), SEC-2 RLS integration test,
real SQL Server audit write through the Mcp host.
Archive only after CI green + user review.
