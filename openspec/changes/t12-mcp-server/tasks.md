# T12 tasks — MCP server

Decisions in design §10 DRAFT — awaiting approval; record
RESOLVED on approval before implementation. Backend/web
unchanged except Mcp host + shared Application/Infrastructure
seams named below. CI-only items ticked as *written* when
done, verified when the CI run covering them is green.
Archive only after CI green + user review.

## 1. SDK, host wiring, configuration

- [ ] 1.1 Pin `ModelContextProtocol.AspNetCore` 2.5.0 in
  `Directory.Packages.props`; reference from Mcp only;
  verify stateless Streamable HTTP + per-request
  `HttpContext` access against the actual package API
  (design §11 stop-and-report conditions)
- [ ] 1.2 Mcp DI mirroring Worker (tenancy, persistence,
  analytics, anomalies, membership access); no connectors/
  ingestion/credential key; `/health/live` unchanged
- [ ] 1.3 `Mcp:SigningKey` + `Mcp:RateLimitPerMinute`
  config, fail-fast outside Development, ephemeral dev key
  warning; compose env passthrough + `.env.example`;
  CI-only key in workflow

## 2. Report token mint + validate

- [ ] 2.1 `IReportTokenService` mint: aud `mcp`, scope
  read, sub/org_id/role/report_id/jti, 10-minute expiry,
  HS256 dedicated key; no HTTP minting endpoint
- [ ] 2.2 Mcp validation middleware/handler: signature,
  issuer, audience, lifetime (≤60s skew), scope, claim
  presence/parseability, known role; any failure 401,
  no query, structured log only
- [ ] 2.3 Token matrix tests: expired, user-token audience
  (SEC-6), bad signature, missing/unparseable claims,
  unknown role, wrong scope → 401 with zero store calls

## 3. Tool framework: authz, validation, envelope, audit

- [ ] 3.1 Tool registry declaring name, permission, input
  schema (`additionalProperties: false`, no tenant field);
  `tools/list` filtered by `Permissions.IsGranted`
  (SEC-3); per-call permission re-check (SEC-4)
- [ ] 3.2 Server-side argument validation: unknown
  properties rejected (SEC-1), types/enums, date format,
  `dateFrom ≤ dateTo`, ≤366 days (SEC-7), limit 1–50
  rejected above (SEC-8)
- [ ] 3.3 Ambient tenant scope per call from token claims
  only; disposed in `finally`; cross-tenant identical
  behaviour (SEC-2)
- [ ] 3.4 Result envelope + `toolCallId` per-report atomic
  sequence; decimal strings verbatim, null ratios stay
  null; string sanitization (control chars, 200 cap);
  structured error codes, no stack/SQL/existence hints
- [ ] 3.5 Audit per authenticated call
  (`report.tool_called`/`report.tool_denied`, sanitized
  args, rowCount, latency, outcome; never payloads/tokens);
  audit failure fails the call; correlation id carried
- [ ] 3.6 Per-org rate limit (60/min default) + 32/report
  cap; structured `mcp.rate_limited`, audited as denied

## 4. Tools

- [ ] 4.1 `get_performance_summary` over
  `AnalyticsService.GetOverviewAsync`;
  `compareToPrevious=false` omits previous/change fields
- [ ] 4.2 `get_campaign_breakdown` over `GetCampaignsAsync`
  page 1; channel enum mapping; best-first sort directions
  (cpa ascending, nulls last); `truncated` from total
- [ ] 4.3 `list_anomalies` over `ListAnomalies` page 1;
  severity/status enum mapping, default status open;
  metricDate range semantics per T10
- [ ] 4.4 `recommendations.read` permission (Analyst+,
  matrix test row) + read store over `Recommendation`;
  `get_budget_recommendations` decimal-string amounts,
  sanitized reason, empty until T16
- [ ] 4.5 Golden envelope tests per tool from seeded-shaped
  fixtures; byte-identical decimal strings vs service DTOs

## 5. Security tests and scans

- [ ] 5.1 SEC-1–SEC-8 named scenarios (unit/host with fake
  stores locally; SEC-2 + RLS backstop as Testcontainers
  integration tests for CI)
- [ ] 5.2 Architecture scans with synthetic-violation
  proofs: no tenant/org/user/role tool argument; no raw
  SQL/Dapper in Mcp; no credential-named output fields;
  Mcp references Infrastructure + Application only
- [ ] 5.3 Denied/invalid/rate-limited calls audited;
  unauthenticated calls query nothing and audit nothing;
  audit-failure fails the call (fault injection)

## 6. Compose smoke and docs

- [ ] 6.1 Compose-smoke MCP step: mint seeded Org A report
  token with CI-only key, `tools/list` = 4 tools,
  `get_performance_summary` non-zero spend envelope,
  Viewer token list omits recommendations tool
- [ ] 6.2 README status/built/verification/roadmap;
  mcp-design/architecture notes if implementation diverges
  (record, don't silently rewrite); design §12 record
- [ ] 6.3 `openspec validate --all` green; archive after
  CI green + user review
