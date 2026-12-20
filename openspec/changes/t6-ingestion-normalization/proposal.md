# T6 — Normalizer, idempotent ingestion, sync worker

Status: IMPLEMENTED 2026-12-20 under user approval of all six
recommended decisions (design.md §10, recorded RESOLVED there).
Change not archived: archive after CI verification + user review,
as with T2–T5. Backlog task T6 in
`docs/task-backlog.md` (depends on T3, T5; FR-3.1 to FR-3.5;
done when "US-3 scenarios pass; backfill twice gives no
duplicates"). T0–T3 done/archived/CI-verified; T4+T5 implemented
and pushed (`96617da`), CI run 50648709822 SUCCESS (both jobs), both unarchived pending
user review. T6 is designed on top
of T5's connector contract and fault seam. Archiving T4/T5 is
out of scope here. One change per task (user instruction
2026-12-20).

## Why

T5 can connect accounts and fetch platform-shaped data, but
nothing lands in the unified schema: Campaign and
DailyCampaignMetric are still empty, `lastSyncUtc` is null (the
flagged T5 deviation from US-2), and every downstream task —
T7 analytics, T10 anomaly detection, the demo itself — reads
rows T6 must produce. T6 is where the three platform dialects
(Google micros, Meta actions, Amazon cents) become one
trustworthy dataset, and where "run it twice, get the same
numbers" (FR-3.3, US-3) is proven, not asserted.

It is also the first background-job task: the Worker stops being
a heartbeat and starts doing tenant-scoped work on a schedule,
with retries against T5's fault seam (FR-3.5) and failure
isolation so one broken account never blocks the rest (US-3).

## What changes

Per `docs/task-backlog.md` T6, `docs/prd.md` FR-3.1–FR-3.5,
FR-2.4 (health values), US-3, NFR-6/NFR-7,
`docs/api-contract.md` sync catalogue, `docs/data-model.md`
(Campaign, DailyCampaignMetric, SyncRun, RawIngestion),
`docs/architecture.md` §4 pipeline:

- **Normalizer** (Application, pure functions per channel):
  platform payload → canonical campaign/metric values. Google
  `cost_micros`/1,000,000 (US-3 verbatim), Amazon cents/100,
  Meta decimal-string spend + `offsite_conversion.fb_pixel_purchase`
  extraction from `actions[]`/`action_values[]`. Money is
  `decimal` end to end; ratios (CTR/CPC/CPA/ROAS) are never
  stored (data-model rule — computed at query time in T7).
- **FX handling (FR-3.4):** Spend/ConversionValue stored in the
  account's original currency with the applied `FxRate`
  (reporting-currency units per 1 original unit) on the row;
  reporting conversion is `Spend × FxRate` at read time (T7).
  V1 rates come from a deterministic seeded/config provider;
  missing-pair behaviour is decision 1 — never a silent 1.
- **Idempotent upsert (FR-3.3):** campaigns by
  `(OrganizationId, AdAccountId, ExternalCampaignId)`, metrics
  by the natural key `(OrganizationId, CampaignId, MetricDate)`
  (`UX_Metric_Natural` is the floor). Re-sync overwrites values
  in place; row count after backfill-twice equals
  campaigns × days (US-3). Raw payloads stored in RawIngestion
  per fetched page before normalization, replayable (30-day
  retention, decision 5).
- **Sync orchestration (FR-3.1):** `POST /ad-accounts/{id}/sync`
  queues a run (202 + SyncRun id; Admin+ per catalogue,
  decision 3), `GET /ad-accounts/{id}/sync-runs` lists recent
  runs. Worker executes queued runs and schedules daily syncs,
  looping organizations with an explicit per-org tenant scope
  (T3 rule). First sync backfills 60 days; incremental syncs
  use an overlap window for late/restated platform data
  (decision 2). One active run per account, claim-enforced.
- **Failure handling (FR-3.5)** against T5's typed errors and
  fault seam: transient/rate-limit retry with bounded backoff
  honouring `RetryAfter` (decision 4); auth failure marks the
  account `Error` with no retry storm; a failed account never
  blocks others; SyncRun + connection health record the
  failure (FR-2.4 closes the T5 deviation: `lastSyncUtc` /
  `lastError` become real).
- **Credential use:** decrypted in exactly one place (T5 rule)
  immediately before connector calls; decrypt failure is an
  account `Error`, never a 500 leaking crypto detail, never
  logged.
- **Additive migration expected:** `SyncRunStatus.Queued`
  (check-constraint update) + filtered unique index for one
  active run per account. No other schema change predicted;
  implementation stops and reports if that proves wrong.
- **Audit:** `adaccount.sync_requested` (actor = caller) and
  `adaccount.sync_succeeded` / `adaccount.sync_failed`
  (actor = system, `UserId` null), fail-closed where a
  transaction exists (T4 rule).

New `ingestion` capability spec: identity is who you are,
membership-access is authorization inside an org,
tenant-context is isolation plumbing, ad-platform-connectors
is the outbound fetch boundary; ingestion is the inbound
pipeline producing the canonical dataset T7/T10 read.

## Scope out

- Analytics API + Redis cache invalidation (T7 — T6 only notes
  the invalidation seam architecture §4 requires after success)
- Frontend sync button / stale-data banner (T8/T9; NFR-7's
  36-hour banner reads `lastSyncUtc` T6 now maintains)
- Anomaly detection (T10 — but seeded anomalies must survive
  normalization byte-for-value; T6 tests pin that)
- Real platform APIs/OAuth (FR-2.5, Phase 3), real FX rate
  feed (v1 seeded/config rates only)
- Dead-letter UI / sync cancellation endpoint (NFR-6's
  dead-letter list is the Failed SyncRun query in v1)
- Archiving T4/T5 (after their CI verdict + user review)

## Forbidden shortcuts

- No float/double money anywhere in the pipeline; decimal only,
  invariant-culture parsing of Meta strings
- No silent FX fallback (rate 1 for a cross-currency row)
  unless decision 1 explicitly chooses it — recommendation is
  fail-visible instead
- No tenant from client input; sync endpoints take the org from
  the token, Worker scopes are explicit per organization
- No sync execution without a tenant scope, and no connector
  call with a credential decrypted anywhere except the single
  T5 decryption point; credential/ciphertext never logged
- No partial-window metric writes: a run's metrics land in one
  transaction or not at all (raw payloads may persist for
  replay — that is their purpose)
- No deleting metric rows because a campaign vanished from a
  later fetch; absence is not zero
- No weakening check constraints (clicks ≤ impressions etc.)
  to make bad platform data fit; invalid rows fail the run
  visibly (design §6)
