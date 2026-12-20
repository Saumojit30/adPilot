# AdPilot — Project Context for OpenSpec

## Purpose

AdPilot is a multi-tenant platform that unifies Google Ads, Meta Ads and
Amazon Ads data into analytics, anomaly alerts, budget recommendations
and MCP-secured AI-written reports (PRD §1). It deliberately mirrors
DeltaX's domain and stack (C#, Python, Vue, SQL Server multi-tenancy,
ELK, REST, BDD, CI/CD) so every design choice doubles as placement /
interview material. The 10-day slice is tasks T0–T14 in
`docs/task-backlog.md`; T15/T16 are droppable. Phase 0/1 are working
code, Phase 2/3 are paper only.

`docs/` is the source of truth: `prd.md`, `architecture.md`,
`data-model.md`, `api-contract.md`, `mcp-design.md`, `task-backlog.md`.
Requirement IDs (FR/NFR/US/SEC/ADR) are cited in proposals, code and
tests. If code and docs disagree, stop and report; do not guess.

## Tech stack

- .NET 10 modular monolith, one solution (`adpilot.sln`), strict
  dependency direction: Domain (no deps, no packages) ← Application ←
  Infrastructure ← Api / Worker / Mcp hosts. An architecture unit test
  fails the build on a forbidden project reference.
- SQL Server 2022, shared schema, `OrganizationId` on every tenant row,
  EF Core for commands, Dapper for analytics reads (later tasks),
  row-level security as second barrier (ADR-002, ADR-009).
- Redis for dashboard aggregate cache (T7); Serilog structured JSON
  logs; ELK behind an optional Compose profile (T15).
- Vue 3 + TypeScript + Vite + Pinia web app (T8/T9, not yet built).
- Python FastAPI AI service (T13, not yet built); MCP server in C#
  inside the .NET solution (ADR-003); mock ad-platform connectors
  behind `IChannelConnector` (T5); fake LLM until T13.
- Tests: xunit v3 on Microsoft.Testing.Platform (vstest's testhost is
  broken by this VM's loopback proxy), Reqnroll BDD specs, Testcontainers
  integration tests against real SQL Server (CI only, see below).
  Package versions pinned centrally in `Directory.Packages.props`;
  nullable + warnings-as-errors everywhere.

## Current state (2026-12-20)

- T0 done (`5aa72fa`): scaffold, health endpoints, correlation ID,
  RFC 9457 problem details, Compose + CI written.
- T1 done (`4103231`, `94ee1e1`): 17-table EF model, InitialCreate
  migration with model-generated RLS (14 protected tables; Membership
  dual-predicate per ADR-009), two-login script, Testcontainers RLS
  suite. Runtime enforcement CI-verified (GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20), both jobs
  success); the development VM itself has no Docker/SQL Server.
- T2 implemented 2026-12-20 under OpenSpec change
  `t2-auth-organizations` (approved with all four recommendations:
  framework PBKDF2, SQLite local test substitute, earliest-org/none
  active-org rule, HS256). Archived 2026-12-20 after CI
  verification (run 50643723645); identity delta folded into
  `openspec/specs/identity/`.
- T3 implemented and archived 2026-12-20 (tenant-context delta
  folded into `openspec/specs/tenant-context/`). Repo pushed to
  https://github.com/Saumojit30/adPilot.git; CI green on 11f8e86.
  Next: T4 roles/invitations/switching/audit.

## Environment constraints

- Development VM: .NET SDK 10.0.405 at `~/workspace/tools/dotnet`
  (add to PATH; `TMPDIR=~/workspace/tools/tmp`, `/tmp` is 512 MB),
  Node 24, Python 3.12, **no Docker, no SQL Server**. Compose-up,
  migration application, RLS runtime behaviour and Testcontainers
  cannot run on this VM; they are verified in GitHub Actions
  (first green run 50643723645, 2026-12-20, commit 11f8e86). New
  claims of that kind stay UNVERIFIED until a CI run covers them;
  never claim a check that did not run. ELK remains unverified.
- Repo origin is https://github.com/Saumojit30/adPilot.git (public,
  pushed 2026-12-20 at user direction). Nothing is pushed without
  the user explicitly saying so; pushes need a transient PAT file
  from the user (never stored). Commit author: Saumojit30
  <santrasaumojit05@gmail.com>.
- No secrets in the repo or logs: local credentials via git-ignored
  `deploy/.env`, environment variables, or user-secrets.

## Conventions for OpenSpec work

User instruction (2026-12-20): use OpenSpec for later AdPilot
development.

- **Proposal before code, one change per backlog task.** Every change
  gets `proposal.md`, `design.md`, `tasks.md` and spec deltas under
  `openspec/changes/<name>/`, is reviewed/approved before
  implementation, and is archived only when its tasks and acceptance
  criteria are done.
- `openspec validate --all` must pass before committing (CLI:
  `~/workspace/tools/openspec/node_modules/.bin/openspec`, v1.16.1).
- Baseline specs in `openspec/specs/` record what the code actually
  does today, including honestly-labelled NOT-yet-verified behaviour —
  not aspirations. Deltas use `## ADDED Requirements` with SHALL
  wording and `#### Scenario:` Given/When/Then blocks.
- Every proposal: scope in/out, cited FR/NFR IDs, open decisions
  surfaced with a recommendation (never silently decided), and a
  Threats to validity / risks section.
- Tenant identity comes only from the verified token / session
  context, never from a request body, query string, or model argument
  (NFR-1, NFR-3). This rule outranks convenience in every design.
- Verification receipts, not adjectives: exact test counts, build
  result, what was run locally vs what remains CI-only.
