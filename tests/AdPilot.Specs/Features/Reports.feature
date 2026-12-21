Feature: AI reports (T14, FR-6.3 to FR-6.5, US-7)
  Queue → worker generation → cited report, against a SQLite
  substitute database with a fake ai-service client. This proves
  application logic only; RLS and the real Api→Worker→ai-service→
  MCP chain are CI-verified via Testcontainers/compose-smoke and
  remain unverified locally.

  Scenario: Analyst asks for last week and gets a cited report
    Given an organization owner for reports
    When the owner queues a report for 2026-12-01 to 2026-12-07
    And the generation worker tick runs
    Then the report is Completed with citations and a tool-call log

  Scenario: Invented figure fails closed
    Given an organization owner for reports
    And the ai-service will reject the draft as invented
    When the owner queues a report for 2026-12-01 to 2026-12-07
    And the generation worker tick runs
    Then the report is Failed with violations and no content

  Scenario: Another organization cannot see the report
    Given an organization owner for reports
    When the owner queues a report for 2026-12-01 to 2026-12-07
    Then a different organization gets 404 for the report

  Scenario: Viewer cannot generate
    Given an organization owner for reports
    Then a viewer in the organization cannot queue a report
