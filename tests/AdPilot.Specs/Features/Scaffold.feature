Feature: Repository scaffold (T0)
  The T0 scaffold exists so later BDD scenarios from the PRD user stories
  (US-1 to US-8) have a home. Real scenarios land with their modules.

  Scenario: Source of truth documents are in the repository
    Given the AdPilot repository
    Then the docs folder contains "prd.md"
    And the docs folder contains "architecture.md"
    And the docs folder contains "mcp-design.md"
