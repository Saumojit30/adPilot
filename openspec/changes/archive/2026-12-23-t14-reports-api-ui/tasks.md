# T14 tasks — Reports API and UI

## 1. Decisions and groundwork
- [x] 1.1 Record §10 decisions RESOLVED on approval
- [x] 1.2 Permissions `reports.read`/`reports.generate`
      in matrix + nav gate correction; matrix tests

## 2. Persistence
- [x] 2.1 Migration: Report failure/violations/
      citations/attempts, ReportToolCall sequence/
      outcome + unique (org, report, sequence);
      offline script regenerated, RLS 14/28 verified

## 3. Reports API
- [x] 3.1 POST /reports queue + audit transaction,
      validation (prompt/range), 202 shape
- [x] 3.2 GET list/detail/tool-calls/export;
      cross-tenant identical 404, no-org 403,
      ungated-endpoint + DTO scans cover new actions

## 4. Generation worker
- [x] 4.1 Claim loop: per-org scope, conditional
      Queued→Running, stale reclaim, attempt bound
- [x] 4.2 Mint at claim (Worker-only signing key,
      role re-validated); ai-service typed client,
      150s timeout, correlation propagation
- [x] 4.3 Atomic persist Completed/Failed + tool-call
      rows + audit; verbatim content/citations;
      transport-failure requeue vs terminal Failed
- [x] 4.4 Failure isolation + structured logging
      (no token/prompt/content in logs or audit)

## 5. Reports UI
- [x] 5.1 List + generate form (presets, gating,
      double-submit guard, URL status filter)
- [x] 5.2 Detail with polling, sanitized markdown
      (marked + DOMPurify allowlist), citation
      linkify, tool-call log, failed state, export
- [x] 5.3 Vitest: XSS payloads inert, citation
      rendering, polling stop conditions, gating

## 6. Tests
- [x] 6.1 Unit: claim race, stale reclaim, attempt
      bound, removed-requester, persist atomicity,
      audit fail-closed, export rules
- [x] 6.2 BDD US-7 scenarios (fake ai-service):
      cited completion, invented-figure Failed,
      cross-tenant isolation, Viewer cannot generate
- [x] 6.3 Integration (Testcontainers): RLS
      invisibility, unique sequence, claim under
      concurrency — CI-only locally

## 7. Wiring and verification
- [x] 7.1 Compose Worker ai-service URL + signing
      key passthrough; .env.example; README status
- [x] 7.2 CI compose-smoke report flow + Playwright
      seeded generate→Completed→citations
- [x] 7.3 Full receipts: build, exact test counts,
      Vitest/lint/typecheck/build, validate --all
- [x] 7.4 Archive only after CI green + user review
      (known-red KPI Playwright test parked)
