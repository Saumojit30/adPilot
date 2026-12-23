# T14 design — Reports API and UI

## 1. Shape

```
Browser ──POST /api/v1/reports──▶ Api ──▶ Report(Queued) ──202 {id}
Worker claim ──▶ mint report token (10 min, T12)
             ──▶ POST ai-service:8000/generate
                   {reportId, prompt, from, to, reportToken, correlationId}
             ──▶ ai-service ──MCP tools──▶ Mcp host (tenant from token)
Worker persist ──▶ Report Completed/Failed + ReportToolCall rows + audit
Browser ──GET /reports/{id} poll──▶ render sanitized markdown + citations
```

The browser talks only to the Api. The Api never
calls the AI service and never holds the MCP signing
key. The Worker is the only minter and the only
ai-service client. Tenant identity flows JWT →
Report row → report token → MCP tools; at no point
does a prompt, body field, or model argument name a
tenant (FR-6.2, US-7 third criterion).

## 2. API surface

All under `/api/v1`, RFC 9457 problems, correlation
id propagated Api → Worker job → ai-service → MCP
audit (NFR-8).

| Endpoint | Permission | Behaviour |
|---|---|---|
| `POST /reports` | `reports.generate` Analyst+ | Validate prompt 1–2000 chars, from≤to, ≤366d (contract date rule); insert Queued + `report.requested` audit, one transaction; 202 `{id, status}` |
| `GET /reports` | `reports.read` Viewer+ | Paged envelope, newest first; optional `status` filter (whitelist, invalid → 400 field error); list DTO omits content |
| `GET /reports/{id}` | `reports.read` Viewer+ | Detail: status, prompt, from/to, requestedBy, created/completed, contentMarkdown + citations + modelName + promptVersion when Completed, failureReason + violations when Failed; cross-tenant → identical 404 |
| `GET /reports/{id}/tool-calls` | `reports.generate` Analyst+ | Ordered by sequence: toolCallId, toolName, arguments, rowCount, latencyMs, outcome. Contract says Analyst for the log behind citations |
| `GET /reports/{id}/export?format=md` | `reports.read` Viewer+ | Completed only (else 409 `report.not_completed`); `text/markdown` attachment, content verbatim + citation footer; `format=pdf` → 400 (deferred, §10.6) |

No-org token on any reports endpoint → 403
`tenant.forbidden` (T3 rule). Request DTOs carry no
tenant/user/role fields (architecture scan). Report
token never in any DTO.

## 3. Minting and execution (Worker)

- New `ReportGenerationService` in the Worker host,
  tick alongside sync/anomaly loops (own cadence
  config `Reports:TickSeconds`, default 10s —
  generation latency is user-visible, unlike hourly
  sync; due rule is simply "Queued rows exist").
- Discovery across orgs follows the T6 pattern:
  enumerate orgs, per-org tenant scope, claim with
  conditional `Queued → Running` update (exactly one
  winner; concurrent ticks/workers safe). Stale
  Running reclaim after 15 min (> 120s generation
  deadline + margin) back to Queued, bounded
  attempts (3) then Failed `generation_timeout`.
- At claim: mint report token via T12
  `IReportTokenService` (register token service +
  `McpOptions` in Worker only — not the MCP tool
  host, not in Api; `Mcp:SigningKey` fail-fast
  outside Development in Worker, matching Mcp host).
  Claims: sub=requester, org_id, role = requester's
  current membership role re-validated at claim
  (removed/demoted since queue → Failed
  `requester_no_longer_member` / mint with current
  role; never the stale queue-time role).
- Call ai-service with `HttpClient` typed client,
  timeout 150s (T13 total deadline 120s + margin),
  correlation id from the Report row's queue-time
  context stored on the row or regenerated with
  report id as the join key. Transport failure
  (connect/timeout/5xx) → retryable: back to Queued
  within attempt bound, then Failed
  `ai_service_unavailable`. A 200 Failed envelope is
  terminal — validator verdicts are not retried.
- Persist in one transaction per report: status,
  CompletedUtc, content/citations/model/promptVersion
  or failureReason/violations, all ReportToolCall
  rows, audit row. Content/citations stored verbatim
  from the envelope — no reformatting (§Forbidden).
  `ResultHash` = SHA-256 over the canonical tool-call
  record (sequence, tool, arguments, rowCount,
  outcome) — tamper-evidence without storing payloads.
- Failure isolation: one report's failure never
  blocks the queue; per-report structured error log
  with report/org ids, never token/prompt content
  beyond length.

## 4. Persistence changes (one migration)

- `Report.FailureReason` nvarchar(512) null,
  `Report.ViolationsJson` nvarchar(max) null,
  `Report.CitationsJson` nvarchar(max) null,
  `Report.Attempts` int default 0.
- `ReportToolCall.Sequence` int (the `toolCallId`
  citation key), `ReportToolCall.Outcome`
  nvarchar(32) (success/denied/error per T13 log).
- Unique `(OrganizationId, ReportId, Sequence)` —
  replay/retry cannot duplicate citation rows.
- Offline `deploy/sql/initial-create.sql`
  regenerated; RLS predicates unchanged (tables
  already protected since T1); verify 14/28 counts.

## 5. Permissions and audit

- `reports.read` Viewer+ (list/detail/export),
  `reports.generate` Analyst+ (POST, tool-calls) —
  contract roles A/V; matrix cells tested, nav gate
  corrected from `analytics.read` to `reports.read`,
  Generate affordance gated on `reports.generate`.
- Audit actions `report.requested`,
  `report.completed`, `report.failed` (actor =
  requester for requested; system actor for
  completed/failed with requester id in payload
  metadata, mirroring anomaly auto-resolve).
  Same-transaction fail-closed for requested and
  persist; audit payload carries ids/status/model,
  never prompt text, content, or tokens.
- T12's per-tool-call audit (`report.tool_called`)
  already covers the MCP leg; T14 adds the lifecycle
  bookends so a report is traceable end to end.

## 6. UI (`web/`)

- `/reports` replaces the placeholder: list table
  (created, prompt excerpt, range, status chip,
  requested by), generate panel (prompt textarea
  with counter, date presets 7/30/custom reusing T9
  range state, submit gated + double-submit guard),
  row click → `/reports/{id}`.
- Detail: status header; while Queued/Running,
  poll every 3s with sequence/epoch guards (T9/T11
  patterns), stop on terminal state, org switch, or
  unmount; elapsed-time hint, no fake progress bar.
- Completed: sanitized markdown render (§7),
  citations list mapping `[tc:N]` → tool name,
  model/promptVersion footer, Export .md button,
  tool-call log table (Analyst+ only; hidden, not
  error, for Viewer).
- Failed: reason + violations in plain language,
  "Generate again" pre-fills the form (new report —
  failed rows are immutable history, §10.4).
- Empty/loading/error states distinguished (T9/T11
  shared components); URL state for status filter.

## 7. Markdown rendering safety

Report markdown is LLM-authored and embeds
tenant-controlled strings (campaign names). Render
pipeline: markdown → HTML via pinned `marked`,
sanitize via pinned `DOMPurify` with a tight
allowlist (headings, lists, tables, emphasis, code;
no raw HTML passthrough, no images, links
`rel=noopener` http/https only), then `v-html` on
the sanitized output only. `[tc:N]` citations are
linkified after sanitization by walking text nodes
(never string-replacing into HTML), scrolling to the
citations list. Unit tests: script/event-handler/
`javascript:` payloads inert, citation linkify
does not break tables/code, numbers render verbatim
(no float formatting anywhere — content is opaque
text).

## 8. Compose / CI wiring

- Compose: Worker gains `AiService__BaseUrl=
  http://ai-service:8000`, `Mcp__SigningKey`
  passthrough (same CI-only key as Mcp host);
  `.env.example` documented. Api unchanged.
- CI compose-smoke: seeded Org A owner POSTs a
  report (fake LLM), polls to Completed, asserts
  content contains `[tc:` citations, tool-calls
  endpoint non-empty, export downloads markdown,
  Viewer can read but POST → 403. Playwright:
  seeded login → Reports → generate → Completed
  with citations visible.
- Known red: compose Playwright KPI test (parked by
  user 2026-12-21). T14 steps are added so their
  pass/fail is independently readable in step logs;
  T14 does not claim CI green while that test is red.

## 9. Acceptance (US-7)

- Ask for last week's performance → Completed,
  every figure cited, figures match dashboard for
  the same range (fake-LLM seeded flow asserts
  citation presence + tool-call log; numeric match
  is T13 validator + T7 totals, already proven).
- Invented figure → validator rejects → report
  Failed with violations, content never shown as
  Completed (fake-LLM invented plan through the
  full stack).
- Model passes another org's id → ignored, token
  tenant wins (T12 SEC tests + T14 cross-tenant
  404/list isolation tests).
- Viewer reads, cannot generate; Analyst generates;
  removed requester fails closed at claim.

## 10. Decisions — RESOLVED 2026-12-21 (all recommendations approved; §10.1 discussed async vs sync, async chosen)

1. **Execution model** — async queue + Worker claim
   + UI polling (ADR-006, contract 202) vs
   synchronous POST awaiting generation (simpler,
   but 120s request, proxy timeouts, contradicts
   ADR/contract) vs Api-host background task
   (lost on restart, no claim discipline).
   *Recommend async Worker as designed; mint at
   claim time in Worker, signing key never in Api.*
2. **Permissions** — generate Analyst+ / read
   Viewer+ / tool-calls Analyst+ (contract) vs
   generate Admin+ (stricter, contradicts contract)
   vs read Analyst+ (hides reports from Viewers
   who can see the same numbers on the dashboard).
   *Recommend contract roles.*
3. **Markdown rendering** — pinned `marked` +
   `DOMPurify` allowlist vs hand-rolled renderer
   (XSS risk, table support pain) vs server-side
   rendering to HTML (moves sanitization to .NET,
   still needs a sanitizer, couples Api to display).
   *Recommend marked + DOMPurify, tests as §7.*
4. **Failed reports** — retained immutable with
   reason/violations, retry = new report vs
   auto-delete failed rows (loses audit/validator
   evidence) vs in-place retry mutating the row
   (breaks citation/audit history).
   *Recommend retain + regenerate-as-new.*
5. **Report params** — prompt + from/to only
   (contract; channel intent lives in the prompt,
   tools filter) vs adding channel/title fields
   (contract change, title derived from prompt
   excerpt + range in UI) vs saved templates
   (scope creep past finish line).
   *Recommend prompt + range only.*
6. **Delete / export** — no delete in v1 (audit
   trail; tenant data deletion is FR-6.5/NFR-13
   later), Markdown export only, PDF deferred per
   PRD cut order vs delete-own-report vs PDF now
   (new dependency + rendering surface at the
   finish line). *Recommend no delete, md export.*

## 11. Risks / notes

- Queue latency: 10s tick + generation time;
  acceptable for reports, stated in UI copy.
- Attempt bound + stale reclaim must not resurrect
  terminal reports or duplicate tool-call rows
  (unique sequence index is the backstop).
- Role re-validation at claim needs membership read
  under tenant scope — reuse T4 patterns, test the
  removed-requester path.
- Fake LLM is the CI/dev default; a real provider
  is config-only (T13) and not required for T14
  acceptance.

## 12. Implementation notes (2026-12-21)

Implemented as designed; deviations/additions recorded honestly:

1. `Report.StartedUtc` added to the §4 migration (claim timestamp)
   — stale-Running reclaim needs a claim time, and `CreatedUtc`
   would punish long-queued reports. Migration
   `20261221140028_T14ReportsQueueOutcome`; offline script
   regenerated idempotent; RLS verified 14 FILTER / 28 BLOCK.
2. Token registration split: `AddAdPilotReportTokens` (options +
   token service only) for the Worker; `AddAdPilotMcp` composes it
   for the Mcp host. The Api registers neither — signing key never
   enters the Api host (§3). Same fail-fast/ephemeral rule.
3. Tool-call rows persist for validator-Failed reports too (the
   log behind the rejection is evidence, FR-6.4); content and
   citations are withheld on Failed exactly as designed.
4. Correlation id for /generate is the report id (the join key
   option in §3) — no correlation column added.
5. No `IHttpClientFactory` package: one pooled singleton
   `HttpClient` (SocketsHttpHandler, 5-minute pooled lifetime,
   150s timeout) for the single internal ai-service.
6. CI honesty (§8): report smoke step placed before Playwright
   with `if: !cancelled()` (MCP/AI smoke steps likewise) so its
   verdict is independently readable while the KPI Playwright
   test is known-red/parked. T14 does not claim CI green.
7. Export download uses an authenticated text fetch
   (`apiRequestText`, same bearer + single-flight refresh) since
   the JSON client cannot return `text/markdown`.

Local receipts: build 0 warnings/errors; UnitTests 411/411
(390 + 8 permission-matrix rows + 13 report tests), Specs 30/30
(+4 US-7), IntegrationTests 1 passed + 52 skipped (3 new T14
Testcontainers tests skip locally, Docker absent), Vitest 64/64
(+11 reports), ESLint/vue-tsc/Vite build clean (ReportDetail
lazy chunk carries marked+DOMPurify), openspec validate --all
15/15. UNVERIFIED until CI: RLS invisibility + unique sequence +
claim concurrency on SQL Server, compose report smoke (real
Api→Worker→ai-service→MCP chain), Playwright generate flow,
migration on a fresh database. Archive only after CI green +
user review (task 7.4 open).
