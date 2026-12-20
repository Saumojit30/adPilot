Feature: Analytics API and cache (T7, FR-4.1 to FR-4.4, US-4, US-5)
  Analytics endpoints over a fake aggregation store and fake cache
  on the SQLite substitute host. This proves metric definitions,
  endpoint behaviour and cache wiring only; SQL aggregation values,
  RLS and real Redis are CI-verified via Testcontainers and remain
  unverified locally.

  Scenario: Overview change versus previous period (US-4)
    Given an organization owner and seeded analytics data
    When the owner requests the overview for 2026-12-01 to 2026-12-07
    Then spend is "1400.00" with previous "700.00" and changePct 100
    And the data is not stale

  Scenario: Trend channel split sums to total (US-4)
    Given an organization owner and seeded analytics data
    When the owner requests the spend trend split by channel
    Then each day's channel values sum to the ungrouped total
    And missing days are zero-filled with hasData false

  Scenario: Stale data flagged (US-4)
    Given an organization owner and seeded analytics data
    And the last successful sync was over 36 hours ago
    When the owner requests the overview for 2026-12-01 to 2026-12-07
    Then isStale is true

  Scenario: Worst performers first with Meta filter (US-5)
    Given an organization owner and seeded analytics data
    When the owner sorts campaigns by CPA descending filtered to Meta
    Then only Meta campaigns appear, highest CPA first, null CPA last

  Scenario: Campaign drill-down daily rows (US-5)
    Given an organization owner and seeded analytics data
    When the owner opens the Meta campaign daily view
    Then 7 daily rows appear with the seeded day present
