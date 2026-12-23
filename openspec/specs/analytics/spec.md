# analytics Specification

## Purpose
Tenant-scoped analytics API (overview, trend, channels, campaigns, campaign daily) with decimal-string money, null ratios on division by zero, and fail-open Redis generation cache (T7).

## Requirements

### Requirement: Overview totals with previous-period change (FR-4.1)

Viewer+ SHALL read overview totals (spend, impressions, clicks,
conversions, revenue, CTR, CPC, CPM, CVR, CPA, ROAS) for an
inclusive date range with change versus the equal-length previous
period. Spend and revenue SHALL be reporting-currency sums using
each row's stamped FxRate. Ratios SHALL be derived from summed
values at read time, never stored or averaged.

#### Scenario: Totals match raw sums (US-4)

- **WHEN** overview is requested for the last 7 days
- **THEN** spend equals the independent sum of Spend × FxRate
  over the org's metric rows in range, and changePct compares
  against the prior 7 days

#### Scenario: Undefined ratio is null

- **WHEN** conversions are zero in range
- **THEN** CPA is null (not zero) and its changePct is null

### Requirement: Trend split by channel sums to total (FR-4.2)

The trend endpoint SHALL return a daily series for a whitelisted
metric, optionally grouped by channel. Every date in range SHALL
appear; missing days carry zero additive value with hasData
false. Channel values SHALL sum to the ungrouped total per day.

#### Scenario: Channel split reconciles (US-4)

- **WHEN** trend is requested with groupBy=channel
- **THEN** for each date the channel values sum to the
  groupBy=none value for that date

### Requirement: Channel and campaign tables (FR-4.3, FR-4.4)

Channels SHALL return one totals row per channel with an ad
account. Campaigns SHALL be a paged, sortable, filterable table
(channel, status, search); null ratios sort last in both
directions. Campaign daily SHALL return zero-filled daily rows;
another tenant's campaign id SHALL return the identical 404 as a
nonexistent id.

#### Scenario: Worst performers first (US-5)

- **WHEN** campaigns are sorted by CPA descending filtered to Meta
- **THEN** only Meta campaigns appear, highest CPA first, null-CPA
  campaigns last

### Requirement: Cache isolation and invalidation (NFR-4, G2)

Cached aggregates SHALL be keyed by organization id, generation,
endpoint and canonical parameters. A successful sync SHALL
invalidate the organization's cached aggregates; account
connect/disconnect/purge SHALL also invalidate. Redis failure
SHALL fail open to the database, never fail the read.

#### Scenario: Cache invalidated after sync

- **WHEN** overview is read, a sync succeeds, and overview is
  read again
- **THEN** the second response reflects the new data, not the
  cached aggregate

#### Scenario: No cross-tenant cache leak

- **WHEN** org A's overview is cached and org B requests the
  same parameters
- **THEN** org B receives only org B's totals

### Requirement: Freshness signalling (NFR-7)

Overview SHALL carry lastSyncUtc (last successful sync across
the org's accounts), asOfUtc, and isStale true when the last
success is over 36 hours old or absent. Freshness fields SHALL
not be served from cache.

#### Scenario: Stale data flagged (US-4)

- **WHEN** the last successful sync is over 36 hours old
- **THEN** isStale is true in the overview response
