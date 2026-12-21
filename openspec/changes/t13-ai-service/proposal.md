# T13 — AI service: MCP client, LLM adapter, numeric validator

Status: IMPLEMENTED 2026-12-21 — all 6 design §10 decisions
approved as recommended (RESOLVED below); not archived
pending CI green + user review. Backlog task T13 in `docs/task-backlog.md`
(depends on T12; FR-6.3, FR-6.4; done when "SEC-9 to
SEC-12 pass with the fake LLM"). T0–T12 implemented;
archiving remains out of scope. One change per task
(user instruction 2026-12-20). User goal: T14 is the
finish line; T13 is the penultimate core task.

## Why

T12 built the only door between an LLM and tenant data:
report-token auth, 4 read-only tools, decimal-string
envelope with per-report `toolCallId`, audit fail-closed.
Nothing yet stands on the other side of that door. T13
builds the Python AI service (`docs/architecture.md`
ADR-001/ADR-008, layout `ai-service/`, port 8000) that
plans tool calls, drafts the report, and — the point of
the design — refuses to save any figure the tools did
not produce (`docs/mcp-design.md` validator rules,
FR-6.4). T14 then adds the reports API/UI that calls it.

Facts verified in-repo that shape the scope:

- **No `ai/` or `ai-service/` folder exists**; compose has
  no ai-service yet (architecture §6 table lists it,
  port 8000, `LLM_API_KEY` in untracked .env). T13 creates
  the service, its Dockerfile, compose wiring, and a CI
  python job from scratch.
- **Validator contract is fully specified** in
  mcp-design: extract every number incl. percentages and
  currency; each carries a `[tc:N]` citation or is a pure
  calendar number; cited value must appear in that tool
  result within half-a-unit-in-last-digit tolerance;
  derived figures only with both inputs cited and
  recomputation matching; recommendations must reference
  a returned recommendation id; one regeneration with
  violations fed back, second failure → Failed with
  violations visible. Temperature 0, prompt `report-v1`,
  max 8 tool calls, fixed token budget.
- **SEC-9..SEC-12 are T13's acceptance**: 9th tool call
  refused + report Failed; injection-named campaign
  sanitized and not followed (fake LLM); invented number
  rejected, never saved Completed; concurrent reports'
  tool-call logs separate per report id.
- **Report persistence exists but is T14's**: `Report` /
  `ReportToolCall` entities (T1, RLS-protected) with
  ContentMarkdown/ModelName/PromptVersion. T13's service
  returns the draft + citations + tool-call log to its
  caller; it never touches the database (forbidden:
  direct DB access from AI service). Saving is T14.
- **Fake LLM is the test/demo default** (ADR-008,
  mcp-design): scripted tool plans and drafts including
  an invented-number draft, no network, no cost, no key.
  Real provider is config-gated behind the same
  `ILlmClient`-equivalent interface. Decision 1.
- **T12 caps differ from mcp-design's 8**: T12 implemented
  60/min/org + 32/report as a server-side backstop. The
  AI service enforces the design's 8-per-report planning
  cap itself (SEC-9); the server cap remains defense in
  depth, not the planning limit.
- **Environment**: Python 3.12.3 on this VM, pip present,
  no uv. Architecture A5 pins Python 3.12. Decision 6.

## What changes

Per mcp-design (validator, generation settings, SEC-9..12),
architecture ADR-001/006/008, FR-6.3/6.4, US-7:

- **`ai-service/` FastAPI app**: `POST /generate`
  (report id, prompt, from/to, report token, correlation
  id) → structured result (status Completed/Failed,
  contentMarkdown, citations, toolCalls log, modelName,
  promptVersion, violations on failure); `GET /health/live`.
  Synchronous generation inside the call (ADR-006 async
  queueing/polling is T14's API shape; the service call
  itself is bounded by timeouts — design §2).
- **MCP client**: streamable HTTP to the Mcp host with
  the report token as bearer; lists role-filtered tools,
  calls them, records every envelope by `toolCallId`.
  User JWT never reaches this service.
- **LLM adapter**: `LlmClient` protocol; `FakeLlmClient`
  deterministic default (scripted plans/drafts incl.
  invented-number and injection cases); real provider
  adapter config-gated, temperature 0, prompt `report-v1`
  with fixed sections (Summary, Channel highlights,
  Anomalies, Recommendations, Data gaps) and `[tc:N]`
  citation instruction; tool output framed as untrusted
  data, never instructions.
- **Tool loop**: max 8 calls/report (9th refused →
  Failed with reason, SEC-9), token budget, per-call and
  total timeouts, structured tool errors surfaced into
  Data gaps, never hidden.
- **Numeric validator**: Decimal-exact extraction and
  checking per mcp-design rules; one repair regeneration
  with exact violations; second failure → Failed, draft
  never returned as Completed (SEC-11).
- **Wiring**: Dockerfile, compose `ai-service` (8000,
  internal only), `.env.example` LLM vars, CI python job
  (pytest with fake LLM + fake MCP), compose-smoke
  generate call against seeded stack with fake LLM.

## Scope out

T14 reports API/UI + token-minting endpoint + saving;
PDF export (FR-6.5); T16 recommendation generation;
streaming responses; multi-turn chat; prompt tuning
beyond `report-v1`; archiving T4–T12.

## Forbidden

Direct DB access from the AI service; tenant/user/role
from the prompt or request body beyond the report token;
numbers in output not traceable to tool results; user
JWT forwarding; secrets (LLM key, report token) in logs;
weakening SEC-9..SEC-12 or validator tolerance to pass.

## Decisions RESOLVED (2026-12-21, user approved recommendations)

1. Fake LLM default + config-gated OpenAI-compatible adapter.
2. Validator reject + one repair + Failed.
3. Tool cap 8 enforced in service (SEC-9).
4. Markdown sections + [tc:N] citations.
5. Report token only; service internal-only in compose.
6. pip + pinned requirements.txt (Python 3.12).
