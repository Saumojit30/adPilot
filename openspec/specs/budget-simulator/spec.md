# budget-simulator Specification

## Purpose
Budget reallocation simulator: diminishing-returns curve fitting, analytic optimizer, saved scenarios with accept/reject, and slider UI; delta measured against the model at the current allocation (T16).

## Requirements

### Requirement: Tenant-scoped baseline
The system SHALL return a simulator baseline for the
token's organization only, over a 30/60/90-day window
ending yesterday UTC, with one row per connected
channel (zero-filled when no data), current daily
average spend/revenue/conversions and ROAS as decimal
strings, recommended and hard bounds, data coverage,
fitted-model summary, confidence, and warnings. Tenant
SHALL come from the verified token, never the request.

#### Scenario: Seeded Org A baseline
- **WHEN** an Org A user requests the 30-day baseline
- **THEN** exactly Google and Meta rows return, both
  confidence medium or high, with a
  `saturation_not_observed` warning and no Amazon row

#### Scenario: Channel with account but no data
- **WHEN** a connected channel has no metric rows in
  the window
- **THEN** it returns zero bounds, low confidence, and
  a `no_data` warning instead of being omitted or
  invented

### Requirement: Honest curve fitting
The ai-service SHALL fit a diminishing-returns power
curve per channel by log-linear OLS over days with
positive spend and outcome, fall back to a flat linear
model with low confidence below 14 usable days or
insufficient spend variation, clamp exponents above 1
with a `saturation_not_observed` warning, report any
outlier-excluded days, and attach confidence to every
fit. It SHALL NOT access the database or receive a
tenant identifier.

#### Scenario: Sparse channel
- **WHEN** a channel has fewer than 14 usable days
- **THEN** the fit is linear fallback, confidence is
  low, and a `sparse_data` warning is present

#### Scenario: Near-linear seeded data
- **WHEN** revenue is proportional to spend in-window
- **THEN** the exponent is clamped to at most 1 and
  the response warns that saturation was not observed

### Requirement: Bounded projection and optimization
The system SHALL project custom allocations and compute
a bounded optimal split at a fixed total daily budget,
returning baseline, projected, delta, expected-impact
range, per-channel marginal ROAS, confidence, reasons,
and warnings. Allocations SHALL sum to the total
exactly to the cent.

#### Scenario: Optimal split on seeded Org A
- **WHEN** the user applies the optimal split at the
  baseline total
- **THEN** spend shifts from Meta to Google (higher
  marginal ROAS on Google in the seeded data; corrected
  pin, design §13.1), Meta lands at its recommended
  min within one cent, and allocations sum to the
  total exactly

### Requirement: Optimizer guardrails
The optimizer SHALL respect recommended bounds, SHALL
NOT increase a low-confidence or no-data channel, and
SHALL return a structured infeasible-bounds error
instead of relaxing bounds. Invalid allocations SHALL
be rejected with field errors, never silently clamped.

#### Scenario: Extrapolation warning
- **WHEN** a custom allocation exceeds twice a
  channel's historical maximum daily spend
- **THEN** the projection carries an
  `extrapolation_beyond_2x_historical_max` warning

#### Scenario: Sum mismatch rejected
- **WHEN** custom allocations do not sum to the total
  daily budget
- **THEN** the API returns 400 field errors and no
  projection

### Requirement: Decimal-string money boundary
Every money, conversion, ratio, and coefficient value
in simulator requests, responses, cache payloads,
internal ai-service payloads, and saved snapshots SHALL
be a decimal string. Float SHALL exist only inside
Python curve math and sanctioned slider/chart geometry.

#### Scenario: Float money rejected
- **WHEN** a projection request sends `totalDailyBudget`
  as a JSON number instead of a string
- **THEN** the API returns 400 and no projection runs

### Requirement: Curve cache invalidation
Fitted curves SHALL be cached per organization under a
key containing the organization id and the T7 analytics
generation, so a successful sync invalidates simulator
curves with analytics aggregates. Redis failure SHALL
fail open to refitting, never to another tenant's
curves or a fabricated projection.

#### Scenario: Sync invalidates curves
- **WHEN** a sync succeeds for the organization
- **THEN** the next baseline refits from current data
  instead of serving pre-sync curves

### Requirement: Saved scenarios and decisions
An Analyst+ user SHALL save a scenario whose projection
is recomputed server-side and stored as an immutable
snapshot with model version, confidence, and warnings.
Accept/reject decisions SHALL be stored with decider
and time, audited in the same transaction, and SHALL
NOT apply any budget to a channel. Another tenant's
scenario id SHALL return an identical 404. Slider
projections SHALL write no audit rows.

#### Scenario: Rejected scenario is retained
- **WHEN** an Analyst rejects a saved scenario and
  reopens it
- **THEN** it shows Rejected with decider and time, the
  snapshot is unchanged, and nothing was applied

#### Scenario: Viewer cannot save
- **WHEN** a Viewer posts a scenario
- **THEN** the API returns 403 and no scenario or audit
  row is created

#### Scenario: Cross-tenant invisibility
- **WHEN** a user requests another organization's
  scenario
- **THEN** the response is 404, indistinguishable from
  a nonexistent id

### Requirement: Internal math endpoint authentication
The ai-service simulator endpoints SHALL require the
dedicated service token, compared in constant time and
never logged or echoed. The user JWT and report token
SHALL NOT be accepted as simulator caller credentials.

#### Scenario: Missing service token
- **WHEN** an internal simulator endpoint is called
  without the service token
- **THEN** it returns 401 and performs no fitting or
  projection
