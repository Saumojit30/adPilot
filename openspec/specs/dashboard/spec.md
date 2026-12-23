# dashboard Specification

## Purpose
Dashboard KPI cards, ECharts trend, channel table, campaigns list and campaign detail, and minimal ad-accounts page (T9).

## Requirements

### Requirement: Overview KPIs with previous-period change (FR-4.1, US-4)

The dashboard SHALL show spend, conversions, ROAS and CPA
for the selected range with percent change versus the
previous equal-length period, formatted from API decimal
strings in the response currency.

#### Scenario: Last 7 days overview

- **WHEN** a user opens the overview for the last 7 days
  with 3 connected channels
- **THEN** total spend, conversions, ROAS and CPA render
  with percent change versus the prior 7 days

#### Scenario: Undefined ratio and change

- **WHEN** the API returns a null ratio or null changePct
- **THEN** the card renders `—`, never 0, infinity or a
  client-recomputed value

### Requirement: Trend chart splittable by channel (FR-4.2, US-4)

The trend chart SHALL plot the selected metric by day and,
when split by channel, the channel values SHALL sum to the
total for each day as guaranteed by the API.

#### Scenario: Split sums to total

- **WHEN** the user splits the trend by channel
- **THEN** each day's channel series values sum to the
  ungrouped total for that day

#### Scenario: Missing day is a gap, not zero

- **WHEN** a day has `hasData` false
- **THEN** the chart shows a break at that day, while a
  zero-with-data day renders as a real zero point

### Requirement: Stale-data banner (US-4)

The overview SHALL show a stale-data banner when the API
reports `isStale`, naming the last successful sync time.

#### Scenario: Sync over 36 hours old

- **WHEN** the last sync is over 36 hours old and the user
  opens the overview
- **THEN** a stale-data banner is shown

### Requirement: Campaign table sort and filter (FR-4.3, US-5)

The campaigns page SHALL sort, filter and paginate
server-side via the analytics API parameters, rendering
null ratios as `—` in their API-determined position.

#### Scenario: Worst Meta performers first

- **WHEN** the user sorts by CPA descending and filters
  to Meta
- **THEN** only Meta campaigns appear, highest CPA first,
  with null-CPA campaigns last

### Requirement: Campaign daily drill-down (FR-4.4, US-5)

Opening a campaign SHALL show its daily metrics for the
selected range, and an unknown or other-tenant campaign id
SHALL render the same not-found state.

#### Scenario: Open a campaign row

- **WHEN** the user opens a campaign row
- **THEN** its daily chart and table for the selected
  range are shown

### Requirement: Exact-value rendering discipline

Displayed figures SHALL be formatted from API decimal
strings; conversion to chart numbers SHALL happen only in
the single sanctioned function and only for chart geometry.

#### Scenario: Tooltip exactness

- **WHEN** a user hovers a trend point
- **THEN** the tooltip shows the exact API value, not a
  float-derived approximation
