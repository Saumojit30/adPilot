# alerts-ui Specification

## Purpose
Alerts page with filters and lifecycle actions, nav open-count badge, and dashboard alerts summary card (T11).

## Requirements

### Requirement: Alerts list presentation (FR-5.2)

The alerts page SHALL list alerts from `GET /api/v1/anomalies`
with severity, status, metric, campaign and channel,
metricDate, observed versus expected, and the API explanation
verbatim, server-paged and server-sorted, with no client-side
anomaly computation.

#### Scenario: Seeded alerts visible

- **WHEN** a seeded Org A user opens `/alerts` after sync
- **THEN** the Spend and CTR High alerts appear with observed
  and expected values and their explanations

#### Scenario: Empty open list

- **WHEN** no alerts match status=Open
- **THEN** an explicit "no open alerts" empty state renders,
  distinguished from filters excluding all alerts

### Requirement: Filter state in URL

Status and severity filters and page SHALL live in URL query
state with defaults per design decision 3; invalid values
SHALL fall back to defaults with URL correction; filter
changes reset to page 1.

#### Scenario: Shared link

- **WHEN** a user opens `/alerts?status=Dismissed&severity=High`
- **THEN** the list shows dismissed High alerts and the
  filter controls reflect the URL

### Requirement: Lifecycle actions (FR-5.3)

Acknowledge, snooze, and dismiss SHALL be offered only with
`anomalies.write`, per the T10 state machine availability;
dismiss SHALL require confirmation naming the false-positive
label consequence; snooze SHALL offer preset durations
within the API 90-day cap. Hiding is UX only — the API
enforces permission server-side.

#### Scenario: Viewer read-only

- **WHEN** a Viewer opens `/alerts`
- **THEN** alerts render with no action controls and no
  error banner

#### Scenario: Analyst acknowledges

- **WHEN** an Analyst acknowledges an Open alert under the
  Open filter
- **THEN** the row leaves the list with a confirmation
  message and the nav badge count decrements

#### Scenario: Raced dismiss

- **WHEN** an action returns 409 `anomaly.already_dismissed`
- **THEN** the problem is shown and the page refetches; no
  locally invented status is displayed

### Requirement: Decimal-string formatting

Observed, expected, and score SHALL render from decimal
strings with string math only: spend as money in the org
reporting currency, CTR fraction as percent, conversions as
grouped decimal. No float conversion SHALL occur.

#### Scenario: CTR percent

- **WHEN** CTR observed is the decimal string for a fraction
- **THEN** it renders as a percent with two decimals computed
  by string point-shift, exact for the stored value

### Requirement: Open-count nav badge

The Alerts nav item SHALL show the open-alert count when
non-zero and the user holds `anomalies.read`, refreshed per
design decision 1, cleared on org switch before refetch so
no cross-org count is shown, with the count in the link's
accessible name.

#### Scenario: Org switch

- **WHEN** the user switches organization
- **THEN** the badge clears immediately and then shows the
  new organization's open count

### Requirement: Tenant and session discipline

Requests SHALL carry no tenant identifier from client state;
org switch SHALL purge list and badge via org epoch;
in-flight requests SHALL abort and out-of-order responses
SHALL never overwrite newer state.

#### Scenario: Filter race

- **WHEN** filters change twice quickly and the first
  response arrives last
- **THEN** the list shows the second filter's results only
