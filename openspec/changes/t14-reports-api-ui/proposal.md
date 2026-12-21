# T14 — Reports API and UI (final core task)

Status: IMPLEMENTED 2026-12-21 — all 6 design §10 decisions
approved as recommended (RESOLVED in design §10; execution
model discussed async vs sync, user chose async Worker queue);
not archived pending CI green + user review (compose Playwright
KPI test known-red/parked — T14 does not claim CI green). Backlog task T14 in
`docs/task-backlog.md` (depends on T13, T8; FR-6.3,
FR-6.5; done when "US-7 scenarios pass end to end").
User goal: **T14 is the finish line** — T0–T13
implemented; T15/T16 optional stretch after.

## Why

Every piece of the report pipeline exists except the
one the user touches. T12 built the MCP door
(report-token auth, 4 read-only tools, audit
fail-closed) but deliberately deferred minting: no
endpoint creates a report token, and `AddAdPilotMcp`
is not registered in the Api host (T12 design §12.1 —
eager fail-fast would break Api startup without an
MCP key, and nothing minted yet). T13 built the AI
service (`POST /generate`, fake/real LLM, Decimal
validator, SEC-9..12) but it is stateless and saves
nothing. T14 closes the loop: a user asks in plain
words, the API queues a Report, a worker mints the
report token and calls the AI service, the result —
content, citations, tool-call log, model/prompt
versions — is persisted tenant-scoped, and the Vue
reports page lists, generates, polls, and renders it
safely. That is US-7 end to end and the core product
complete.

Facts verified in-repo that shape the scope:

- **Contract already pinned** (`docs/api-contract.md`):
  `POST /reports` Analyst+, body `{prompt, from, to}`,
  202 `{id, status:"Queued"}`; `GET /reports` Viewer+
  history; `GET /reports/{id}` Viewer+, poll until
  Completed/Failed, returns `contentMarkdown`,
  `citations:[{toolCallId, toolName}]`, `modelName`,
  `promptVersion`; `GET /reports/{id}/tool-calls`
  Analyst+; `GET /reports/{id}/export?format=md|pdf`
  Viewer+ (FR-6.5, priority S; PRD cut order drops
  PDF export first).
- **ADR-006 already decided async**: POST returns
  immediately, client polls, status
  Queued/Running/Completed/Failed. The `ReportStatus`
  enum and `Report`/`ReportToolCall` entities exist
  (T1, RLS-protected, composite tenant FKs, prompt
  ≤2000, date-range check). T14 is the first writer.
- **Entity gaps need one migration**: `Report` has no
  failure reason/violations or citations storage;
  `ReportToolCall` has ToolName/ArgumentsJson/
  ResultHash/RowCount/LatencyMs but no per-report
  sequence (`toolCallId`, the citation key) or
  outcome. T13's envelope returns all of these;
  T14 persists them verbatim.
- **Token minting point matters**: report tokens live
  10 minutes (T12). Minting at POST time risks expiry
  while queued; minting at execution time in the
  Worker keeps the window tight and keeps
  `Mcp:SigningKey` out of the Api host entirely
  (design §3, decision 1).
- **Permissions**: no `reports.*` permissions exist
  yet; nav placeholder gates Reports on
  `analytics.read` (T8 era, same bug class T11 fixed
  for Alerts). T14 adds `reports.read` Viewer+ /
  `reports.generate` Analyst+ per contract roles and
  corrects the nav gate.
- **Web**: `/reports` is a T8 placeholder route. No
  markdown library is installed; rendering
  LLM-authored markdown is an XSS surface (campaign
  names flow into report text), so renderer +
  sanitizer choice is a security decision (§10.3).
- **Compose**: ai-service exists (T13, port 8000,
  fake LLM default); Worker exists (sync/anomaly
  loops). T14 wires Worker→ai-service URL and the
  MCP signing key into the Worker service; Api needs
  neither.

## What changes

- **Reports API** (`/api/v1/reports`): POST queue
  (202), GET list (paged, newest first), GET detail,
  GET tool-calls, GET export (Markdown). Tenant and
  actor from JWT claims only; cross-tenant id →
  identical 404; no-org token → 403
  `tenant.forbidden`; ungated-endpoint scan covers
  the new actions.
- **Generation worker**: claims Queued reports
  (conditional update, stale-Running reclaim like
  T6 sync), mints the report token at claim time,
  calls ai-service `POST /generate` (bounded
  timeout > T13's 120s deadline), persists outcome
  atomically: Completed + content/citations/model/
  promptVersion/tool-call rows, or Failed + reason/
  violations with content withheld. Audit
  `report.requested` / `report.completed` /
  `report.failed` fail-closed where a transaction
  exists. Report token and user JWT never appear in
  responses, logs, or audit payloads.
- **Migration**: `Report.FailureReason`,
  `Report.CitationsJson`, `ReportToolCall.Sequence`,
  `ReportToolCall.Outcome`; offline script
  regenerated; RLS unchanged (14 FILTER / 28 BLOCK).
- **Reports UI**: list with status chips, generate
  form (prompt + date range presets), detail view
  polling while Queued/Running, sanitized markdown
  rendering with `[tc:N]` citations surfaced,
  tool-call log for Analyst+, failed state with
  reason, export download. Affordances gated on
  `reports.generate`; hiding is UX, API enforces.
- **Verification**: unit + BDD US-7 scenarios
  (fake ai-service client), Playwright seeded
  generate→Completed→citations flow in compose,
  CI smoke through the real Api→Worker→ai-service→
  MCP chain with the fake LLM.

## Scope out

- T15 ELK, T16 budget recommendations (optional
  stretch, user goal ends at T14).
- PDF export (PRD cut order; Markdown export only),
  report editing/versioning UI (each generation is a
  new immutable row — that is the versioning),
  scheduled/recurring reports, sharing links,
  archiving T4–T13 (after CI green + review).

## Forbidden shortcuts

- User JWT forwarded to ai-service or MCP; report
  token in any response/log/audit row.
- Tenant, role, or requester taken from the request
  body; prompt used to widen tenant scope.
- Raw/unsanitized HTML rendering of report markdown;
  `v-html` on unsanitized content.
- Editing, rounding, or reformatting report numbers
  or citations after the T13 validator — persisted
  and rendered verbatim.
- Synchronous generation inside the POST request
  (ADR-006) or unbounded queue/claim behaviour.
- Weakening T12/T13 gates (token lifetime, tool cap,
  validator) to make the flow pass.
