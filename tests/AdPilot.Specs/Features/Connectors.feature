Feature: Ad account connectors (T5, FR-2.1 to FR-2.3, US-2)
  Connect/disconnect over HTTP against a SQLite substitute database.
  This proves use-case logic only; RLS behaviour is CI-verified via
  Testcontainers and remains unverified locally.

  Scenario: Admin connects an account and the credential is never returned
    Given an organization owner for connectors
    When the owner connects the seed Google account
    Then the connector response is 201
    And the response contains no credential
    And the account appears as Connected

  Scenario: Analyst cannot connect an account
    Given an organization with an Analyst member
    When the Analyst connects the seed Meta account
    Then the connector response is 403 with code "auth.forbidden"
    And no ad account is listed

  Scenario: Disconnect wipes the credential and keeps the account
    Given an organization owner for connectors
    And the owner has connected the seed Google account
    When the owner disconnects the account
    Then the connector response is 204
    And the account appears as Disconnected
