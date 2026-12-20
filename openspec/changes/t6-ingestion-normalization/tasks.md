# T6 tasks — normalizer, idempotent ingestion, sync worker

Planning only at draft time. Implementation starts after user
approves the six decisions in design.md §10. Archive only after
CI verification + user review, as with T2–T5.

## 1. Schema + queue claim (FR-3.1)

- [ ] 1.1 Additive migration: `SyncRunStatus.Queued`
      (check-constraint update) + filtered unique index
      `UX_SyncRun_ActivePerAccount` (one Queued/Running run
      per account); offline SQL script regenerated; stop and
      report if further schema change proves necessary
- [ ] 1.2 Queue use case: insert Queued run or return the
      existing active run (idempotent POST); window
      resolution (explicit range / 60-day first backfill /
      incremental + overlap per decision 2)
- [ ] 1.3 Claim (conditional Queued → Running) + stale
      Running reclaim after timeout (design §5)

## 2. Normalizer + FX (FR-3.2, FR-3.4)

- [ ] 2.1 Pure per-channel normalizers (Google micros, Meta
      spend-string + purchase-action extraction, Amazon
      cents); decimal-only, invariant parsing, single
      rounding rule; golden-value tests incl. US-3 micros
- [ ] 2.2 `IFxRateProvider` seeded/config table, date-aware
      interface; rate stamped per row, direction pinned
      (design §3); missing-pair behaviour per decision 1
- [ ] 2.3 Data-quality guards (design §6): constraint
      violations fail the run visibly; duplicate raw
      campaign-day last-wins + counted

## 3. Upsert + raw storage (FR-3.3)

- [ ] 3.1 Campaign upsert by external id (status/budget
      overwrite; absent campaigns kept)
- [ ] 3.2 Metric batch upsert on natural key, one transaction
      per run with SyncRun/health/audit; overwrite-in-place
      + count/value invariance tests (backfill twice, US-3)
- [ ] 3.3 RawIngestion per page before normalization; replay
      use case + test; retention purge per decision 5

## 4. Sync execution + failure handling (FR-3.5, FR-2.4)

- [ ] 4.1 Sync executor: per-org scope, credential decrypt at
      the single T5 point, paged fetch, pipeline §1 ordering
- [ ] 4.2 Retry policy per decision 4 (typed errors,
      RetryAfter cap, shared budget, TimeProvider fake-clock
      tests via T5 fault seam)
- [ ] 4.3 Auth/decrypt failure → account Error, no retry,
      scheduled skip; success → lastSyncUtc/lastError/Status
      health updates; failure isolation across accounts/orgs
- [ ] 4.4 Audit `adaccount.sync_requested` /
      `sync_succeeded` / `sync_failed`, fail-closed;
      `ISyncCompletionHook` no-op seam for T7

## 5. Endpoints + permissions (FR-3.1)

- [ ] 5.1 `adaccounts.sync` permission (decision 3) + matrix
      rows; ungated-endpoint scan covers new actions
- [ ] 5.2 `POST /ad-accounts/{id}/sync` (202, validation,
      disconnected 409, cross-tenant identical 404) and
      `GET /ad-accounts/{id}/sync-runs` (paged, newest first)
- [ ] 5.3 Api contract + README roadmap/status updates;
      credential-absence scan/smoke grep

## 6. Worker scheduling (FR-3.1, NFR-7)

- [ ] 6.1 Scheduler per decision 6: org loop, per-org scope,
      due-account discovery, queued-run execution,
      cancellation/shutdown behaviour (design §5)
- [ ] 6.2 Compose env passthrough for sync config; Worker
      heartbeat retained or replaced deliberately, stated

## 7. Verification

- [ ] 7.1 UnitTests: normalizer/FX/guards, idempotency,
      retry/fake-clock, queue/claim/reclaim, seeded-anomaly
      canonical values after sync, permission cells
- [ ] 7.2 Specs (Reqnroll): US-3 scenarios on SQLite
      substitute, labelled as such
- [ ] 7.3 IntegrationTests written (CI-only): upsert/claim/
      index under RLS, concurrent POST, migration on
      T1+T4 schema, audit grant, seeded-org worker loop
- [ ] 7.4 Build 0/0, exact test counts, validate --all,
      live smoke (health, unauthenticated sync 401, no
      credential in logs); record verification in change docs
- [ ] 7.5 Archive change after CI green + user review
