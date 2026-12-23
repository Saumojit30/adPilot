# ingestion Specification

## Purpose
Sync queue and Worker execution, per-channel normalization to decimal money with stamped FX rates, idempotent upserts, raw payload retention and replay (T6).

## Requirements

### Requirement: Platform rows normalize to one canonical schema (FR-3.2)

Each channel's raw daily rows SHALL map to canonical
spend/impressions/clicks/conversions/conversion-value in
decimal money: Google micros divided by 1,000,000, Amazon
cents divided by 100, Meta decimal-string spend with
conversions extracted from the purchase action only. Ratios
SHALL NOT be stored.

#### Scenario: Google micros become spend (US-3)

- **WHEN** a Google row with `cost_micros` 1,500,000 is
  normalized
- **THEN** canonical spend is exactly 1.5000 in the account
  currency

#### Scenario: Meta actions are not double-counted

- **WHEN** a Meta row carries purchase plus other action
  types
- **THEN** conversions equal the purchase action value only,
  and a missing purchase action yields zero

### Requirement: Sync is idempotent on the natural key (FR-3.3)

Re-running a sync for the same account and window SHALL NOT
duplicate metric rows; restated values SHALL overwrite in
place on `(OrganizationId, CampaignId, MetricDate)`. A run's
metrics SHALL land in one transaction or not at all.

#### Scenario: Backfill twice, same rows (US-3)

- **WHEN** a 60-day backfill runs twice for one account
- **THEN** row count equals campaigns × 60 both times and
  values are identical after the second run

#### Scenario: Restated day overwrites

- **WHEN** a re-sync returns a changed spend for an existing
  campaign-day
- **THEN** the existing row carries the new value and no new
  row exists

### Requirement: Manual and scheduled sync with one active run (FR-3.1)

Admin+ SHALL queue a sync or backfill per account (202 with
the SyncRun id); queueing while a run is active SHALL return
that run. The Worker SHALL execute queued and scheduled daily
syncs under per-organization tenant scopes.

#### Scenario: Double queue is idempotent

- **WHEN** sync is POSTed twice for one account before the
  Worker claims the run
- **THEN** both responses carry the same SyncRun id and one
  run exists

#### Scenario: Analyst cannot queue a sync

- **WHEN** an Analyst POSTs a sync
- **THEN** the response is 403 and no SyncRun is created

### Requirement: Failures retry bounded and stay isolated (FR-3.5)

Transient and rate-limit failures SHALL retry within a bounded
budget honouring `RetryAfter`; auth failure SHALL mark the
account Error without retry and scheduled syncs SHALL skip
Error accounts. One account's failure SHALL NOT block others,
and connection health SHALL show the failure (FR-2.4).

#### Scenario: One account fails, others update (US-3)

- **WHEN** one account's connector fails permanently during a
  multi-account sync
- **THEN** other accounts' metrics land, the failed account
  shows the error in connection health, and its `lastSyncUtc`
  is unchanged

#### Scenario: Transient failure recovers

- **WHEN** the connector fails transiently twice then
  succeeds
- **THEN** the run succeeds and rows land exactly once

### Requirement: Original currency with stored FX rate (FR-3.4)

Metrics SHALL store spend in the account's original currency
with the applied `FxRate` (reporting units per original unit)
stamped on the row; same-currency rows SHALL carry rate 1. A
missing rate pair SHALL behave per the approved decision —
never a silent rate of 1 for cross-currency rows.

#### Scenario: Cross-currency row carries its rate

- **WHEN** an INR account syncs into a USD-reporting org
- **THEN** rows store INR spend with the INR→USD rate used,
  so reporting spend is spend × rate

### Requirement: Raw payloads retained for replay

Every fetched page's raw payload SHALL be stored in
RawIngestion before normalization, tenant- and SyncRun-scoped,
retained per the approved decision, and replayable without
re-calling the platform.

#### Scenario: Replay after normalizer fix

- **WHEN** stored raw payloads are replayed for a window
- **THEN** canonical rows match a fresh sync of that window
  with no duplicates
