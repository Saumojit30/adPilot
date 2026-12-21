Feature: Anomaly alerts (T10, FR-5.1 to FR-5.3, US-6)
  Detector + lifecycle against a SQLite substitute database. This
  proves application logic only; RLS behaviour is CI-verified via
  Testcontainers and remains unverified locally.

  Scenario: Three-times spend raises a High alert
    Given an organization owner with a connected seed Google account
    When the owner queues a 60-day backfill and the worker tick runs
    Then a High Spend alert exists with observed above expected

  Scenario: Normal variation raises no alert
    Given the seeded demo organizations
    When the worker tick runs
    Then Org C has no alerts

  Scenario: Dismissal is stored as a label and not re-fired
    Given an organization owner with a connected seed Google account
    When the owner queues a 60-day backfill and the worker tick runs
    And the owner dismisses the Spend alert
    And the worker tick runs again
    Then the Spend alert is still Dismissed and no new Spend alert exists
