Feature: Budget simulator (T16, FR-7.2 to FR-7.3, US-8)
  Interactive what-if over seeded channel data, against a SQLite
  substitute database with fake history/ai-service/cache. This
  proves application logic only; RLS, real Redis generation
  invalidation, and the compose Api to ai-service chain are
  CI-verified and remain unverified locally.

  Scenario: Optimal split moves budget within bounds
    Given an organization owner for the simulator
    When the owner applies the optimal split at the baseline total
    Then allocations sum to the total exactly with reasons and warnings

  Scenario: Rejected scenario is stored with decider
    Given an organization owner for the simulator
    When the owner saves and rejects a scenario
    Then it shows Rejected with decider and nothing was applied

  Scenario: Viewer cannot save
    Given an organization owner for the simulator
    Then a viewer in the organization cannot save a scenario

  Scenario: Tenant field in body is rejected
    Given an organization owner for the simulator
    Then a projection naming another organization is rejected
