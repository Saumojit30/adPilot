Feature: Ingestion and normalization (T6, FR-3.1 to FR-3.5, US-3)
  Sync execution against a SQLite substitute database. This proves
  pipeline logic only; RLS behaviour is CI-verified via
  Testcontainers and remains unverified locally.

  Scenario: Backfill twice gives no duplicates
    Given an organization owner with a connected seed Google account
    When the owner queues a 60-day backfill and the worker tick runs
    Then the sync run succeeded with 360 rows
    When the owner queues the same backfill and the worker tick runs
    Then the metric row count is still 360

  Scenario: Google cost_micros become canonical spend
    Given a Google daily row with cost_micros 1500000
    When the row is normalized
    Then canonical spend is 1.5

  Scenario: One account fails, others update and health shows it
    Given the seeded demo organizations
    And one seeded account has a corrupted credential
    When the worker tick runs
    Then the other seeded accounts have metrics and a last-sync time
    And the corrupted account shows Error with no last-sync time
