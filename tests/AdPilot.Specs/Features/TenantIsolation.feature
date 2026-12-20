Feature: Tenant isolation (T3, NFR-1/FR-1.5)
  The sample ad-accounts endpoint proves the tenant plumbing over HTTP
  against a SQLite substitute database. This proves the application
  barrier only; SQL Server RLS and session context are CI-verified
  via Testcontainers and remain unverified locally.

  Scenario: List returns only the caller's tenant accounts
    Given two organizations each with an ad account
    When the first organization lists ad accounts
    Then only the first organization's account is returned
    And no credential material is present

  Scenario: Cross-tenant account id returns 404
    Given two organizations each with an ad account
    When the first organization requests the second organization's account
    Then the response is 404 problem details

  Scenario: No-organization token cannot use tenant endpoints
    Given a registered user with no organization
    When the user lists ad accounts
    Then the response is 403 with code "tenant.forbidden"
