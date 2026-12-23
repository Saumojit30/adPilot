# anomaly-alerts Specification

## Purpose
Statistical anomaly detection (trailing median/MAD, dual gate) over synced metrics, deduplicated alerts, and acknowledge/snooze/dismiss lifecycle API (T10).

## Requirements

### Requirement: Baseline scoring (FR-5.1, ADR-007)

The detector SHALL score each campaign metric day against the
median and median absolute deviation of the trailing 14
calendar days excluding the evaluated day, requiring at least
10 days with data, using decimal arithmetic only.

#### Scenario: Warm-up campaign

- **WHEN** a campaign has fewer than 10 days of metric data
  before the evaluated day
- **THEN** no alert is created for that day and no error is
  raised

#### Scenario: Flat baseline

- **WHEN** the baseline MAD is zero and the evaluated day
  passes the relative gate plus the minimum absolute delta
- **THEN** an alert is created with a deterministic stored
  score; a normal day on the same flat baseline creates none

### Requirement: Directional rules with dual gates (FR-5.1, US-6)

The detector SHALL evaluate exactly three directional rules —
spend spike up, CTR drop, conversions collapse — each
requiring both its relative-deviation gate and the robust
z-score gate, with minimum-volume guards, so one root cause
produces one alert.

#### Scenario: Spend three times baseline

- **WHEN** a campaign's daily spend is 3 times its 14-day
  median and passes the volume guard
- **THEN** a High-severity Spend alert is created with
  observed and expected values and a plain-language
  explanation

#### Scenario: CTR event does not triple-alert

- **WHEN** CTR falls to 0.40 times its median and spend and
  conversions mechanically fall to 0.40 times theirs
- **THEN** exactly one alert is created, on CTR

#### Scenario: Normal variation and weekends

- **WHEN** spend dips 20% on a weekend or rises 10% on a
  noise day
- **THEN** no alert is created at any sensitivity setting

#### Scenario: Paused campaign

- **WHEN** conversions are zero while spend is also zero
- **THEN** no conversions alert is created

### Requirement: Seeded acceptance (backlog T10 done-when)

Over the seeded dataset the detector SHALL produce exactly
the three pinned alerts in the scenario below and no others.

#### Scenario: Full seeded backfill

- **WHEN** all seeded accounts sync their 60-day backfill and
  evaluation runs
- **THEN** exactly three alerts exist — Org A Google Brand
  Search Spend day 52 High, Org A Meta Prospecting Ctr day 55
  High, Org B Amazon Sponsored Products Conversions day 57
  High — and weekend, noise-day and paused-campaign patterns
  produce none

### Requirement: Triggering and evaluation window (FR-5.1)

Evaluation SHALL run after each successful sync over every
date in the sync window plus its 14-day baseline shadow, and
an hourly Worker sweep SHALL re-evaluate the trailing 7 days
per organization; evaluation failure SHALL never fail a
committed sync.

#### Scenario: Backfill anomalies are found

- **WHEN** a first sync backfills 60 days containing an
  anomaly on day 52
- **THEN** the day-52 alert is created even though it is not
  the latest day

#### Scenario: Hook failure self-heals

- **WHEN** post-sync evaluation fails
- **THEN** the sync still succeeds and the Worker sweep later
  creates the missed alert exactly once

### Requirement: Dedupe and restatement (FR-5.3)

Alerts SHALL be unique per organization, campaign, metric and
metric date, and re-evaluation SHALL never resurrect an
acknowledged, snoozed or dismissed alert for that date.

#### Scenario: Re-sync creates no duplicates

- **WHEN** the same window syncs again with identical data
- **THEN** no new alert rows are created and existing
  statuses are unchanged

#### Scenario: Dismissal label survives

- **WHEN** a user dismisses an alert as a false positive and
  the detector re-evaluates that date
- **THEN** the alert stays Dismissed and no new alert for that
  date appears

#### Scenario: Restatement clears the condition

- **WHEN** restated data removes the deviation behind an Open
  alert
- **THEN** the alert is auto-resolved with no user actor and
  an audit row records it

### Requirement: Alert lifecycle API (FR-5.2, FR-5.3)

The API SHALL list alerts paged with status, severity and
date-range filters, and SHALL support acknowledge, snooze
until a future date, and dismiss, recording observed versus
expected, severity and explanation as decimal strings.

#### Scenario: Acknowledge, snooze, dismiss

- **WHEN** an Analyst acknowledges, snoozes or dismisses an
  alert
- **THEN** the status, resolver and timestamp are recorded
  and an audit row is written in the same transaction

#### Scenario: Expired snooze reopens

- **WHEN** a snoozed alert's snooze-until time passes
- **THEN** it reads as Open again

#### Scenario: Invalid transitions

- **WHEN** a dismissed alert is acknowledged or snoozed
- **THEN** the API returns 409; repeating acknowledge or
  dismiss is idempotent

### Requirement: Permissions and tenant isolation

Reading alerts SHALL require `anomalies.read` (Viewer and
above) and lifecycle actions SHALL require `anomalies.write`
(Analyst and above); alerts and detector input SHALL be
invisible across tenants, with cross-tenant ids returning an
identical 404.

#### Scenario: Viewer cannot act

- **WHEN** a Viewer attempts to acknowledge an alert
- **THEN** the API returns 403 while listing still succeeds

#### Scenario: Cross-tenant alert id

- **WHEN** a user requests an alert id belonging to another
  organization
- **THEN** the response is the same 404 as for an unknown id
