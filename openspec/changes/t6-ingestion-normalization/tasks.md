# T6 tasks — normalizer, idempotent ingestion, sync worker

Implemented 2026-12-20 after user approved all six recommended
decisions (design.md §10 RESOLVED). Archive only after CI
verification + user review, as with T2–T5 — task 7.5 stays open.

## 1. Schema + queue claim (FR-3.1)

- [x] 1.1 Additive migration: `SyncRunStatus.Queued`
      (check-constraint update) + filtered unique index
      `UX_SyncRun_ActivePerAccount` (one Queued/Running run
      per account); offline SQL script regenerated; stop and
      report if further schema change proves necessary
- [x] 1.2 Queue use case: insert Queued run or return the
      existing active run (idempotent POST); window
      resolution (explicit range / 60-day first backfill /
      incremental + overlap per decision 2)
- [x] 1.3 Claim (conditional Queued → Running) + stale
      Running reclaim after timeout (design §5)

## 2. Normalizer + FX (FR-3.2, FR-3.4)

- [x] 2.1 Pure per-channel normalizers (Google micros, Meta
      spend-string + purchase-action extraction, Amazon
      cents); decimal-only, invariant parsing, single
      rounding rule; golden-value tests incl. US-3 micros
- [x] 2.2 `IFxRateProvider` seeded/config table, date-aware
      interface; rate stamped per row, direction pinned
      (design §3); missing-pair behaviour per decision 1
- [x] 2.3 Data-quality guards (design §6): constraint
      violations fail the run visibly; duplicate raw
      campaign-day last-wins + counted

## 3. Upsert + raw storage (FR-3.3)

- [x] 3.1 Campaign upsert by external id (status/budget
      overwrite; absent campaigns kept)
- [x] 3.2 Metric batch upsert on natural key, one transaction
      per run with SyncRun/health/audit; overwrite-in-place
      + count/value invariance tests (backfill twice, US-3)
- [x] 3.3 RawIngestion per page before normalization; replay
      use case + test; retention purge per decision 5

## 4. Sync execution + failure handling (FR-3.5, FR-2.4)

- [x] 4.1 Sync executor: per-org scope, credential decrypt at
      the single T5 point, paged fetch, pipeline §1 ordering
- [x] 4.2 Retry policy per decision 4 (typed errors,
      RetryAfter cap, shared budget, TimeProvider fake-clock
      tests via T5 fault seam)
- [x] 4.3 Auth/decrypt failure → account Error, no retry,
      scheduled skip; success → lastSyncUtc/lastError/Status
      health updates; failure isolation across accounts/orgs
- [x] 4.4 Audit `adaccount.sync_requested` /
      `sync_succeeded` / `sync_failed`, fail-closed;
      `ISyncCompletionHook` no-op seam for T7

## 5. Endpoints + permissions (FR-3.1)

- [x] 5.1 `adaccounts.sync` permission (decision 3) + matrix
      rows; ungated-endpoint scan covers new actions
- [x] 5.2 `POST /ad-accounts/{id}/sync` (202, validation,
      disconnected 409, cross-tenant identical 404) and
      `GET /ad-accounts/{id}/sync-runs` (paged, newest first)
- [x] 5.3 Api contract + README roadmap/status updates;
      credential-absence scan/smoke grep

## 6. Worker scheduling (FR-3.1, NFR-7)

- [x] 6.1 Scheduler per decision 6: org loop, per-org scope,
      due-account discovery, queued-run execution,
      cancellation/shutdown behaviour (design §5)
- [x] 6.2 Compose env passthrough for sync config; Worker
      heartbeat retained or replaced deliberately, stated

## 7. Verification

- [x] 7.1 UnitTests: normalizer/FX/guards, idempotency,
      retry/fake-clock, queue/claim/reclaim, seeded-anomaly
      canonical values after sync, permission cells
- [x] 7.2 Specs (Reqnroll): US-3 scenarios on SQLite
      substitute, labelled as such
- [x] 7.3 IntegrationTests written (CI-only, ticked as written):
      upsert/claim/index under RLS, concurrent queue, migration
      shape, audit grant, seeded-org worker loop — 5 new tests,
      skipped locally (DockerUnavailable), run in CI
- [x] 7.4 Build 0/0; UnitTests 256/256, Specs 18/18,
      IntegrationTests 1 passed + 40 skipped (DockerUnavailable);
      validate --all 7/7; live smoke: /health/live 200,
      /health/ready 503 naming sqlserver+redis, unauthenticated
      sync 401 auth.unauthorized, credential absent from logs;
      Worker sync loop starts (ephemeral-key warning in
      Development). Recorded 2026-12-20.
- [ ] 7.5 Archive change after CI green + user review

## 8. Bugfix 2026-12-21 — first-sync latency (CI 50715364178)

- [x] 8.1 Due-check tick hourly → 1 minute default
      (`Sync:TickMinutes`); due rule unchanged (design §12)
- [x] 8.2 T10 anomaly sweep decoupled from tick: at most once per
      `Anomaly:SweepMinutes` (default 60), tracked in scheduler,
      `AnomalySweepRan` on tick report + Worker log
- [x] 8.3 Cadence tests: config defaults/overrides/fallback,
      never-synced picked up next tick, sweep cadence fake-clock
- [x] 8.4 Docs: README, api-contract, compose/.env comments,
      T10 design sweep note
- [ ] 8.5 CI green: compose-smoke seeded KPI poll passes on the
      real stack (archive stays blocked on this + user review)

## 9. Bugfix 2026-12-21 — sync poisoning (CI 50793379846)

- [x] 9.1 `FailRunAsync` isolation: clear change tracker,
      re-fetch run/account; pending inserts from a failed
      `CompleteRunSuccessAsync` cannot rethrow or strand the
      run Running (design §13)
- [x] 9.2 Executor failure-recording wrapped + logged;
      scheduler per-org/per-run/sweep catches log structured
      errors with ids, never count-only
- [x] 9.3 Regression tests `SyncPoisoningTests`: poisoned
      context, account freed for next queue, scheduler log
- [x] 9.4 CI compose-smoke diagnostic before Playwright:
      poll seeded lastSyncUtc ~180s, dump sync-runs + Worker
      logs + overview 30d/60d on timeout
- [ ] 9.5 CI green: diagnostic + Playwright seeded KPI poll
      pass on the real stack (archive stays blocked)
