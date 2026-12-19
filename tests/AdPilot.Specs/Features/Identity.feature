Feature: Identity (T2, FR-1.1/FR-1.2)
  Register, sign in, and create an organization, exercised over HTTP
  against a SQLite substitute database. This proves endpoint and token
  logic only; it proves nothing about SQL Server RLS or the ADR-009
  bootstrap predicates (CI Testcontainers suite).

  Scenario: Register then login and see myself
    Given a new user registers
    When the user logs in
    Then login returns access and refresh tokens
    And GET /me shows that user with no active organization

  Scenario: Weak password is rejected
    When a new user registers with a weak password
    Then registration is rejected with a password field error

  Scenario: Wrong credentials get a generic 401
    Given a new user registers
    When the user logs in with a wrong password
    Then login fails with code "auth.invalid_credentials"

  Scenario: Create an organization and become its Owner
    Given a new user registers
    And the user logs in
    When the user creates an organization
    Then they are its Owner
    And GET /me lists the Owner membership
