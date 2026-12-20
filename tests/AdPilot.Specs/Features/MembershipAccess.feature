Feature: Membership access (T4, FR-1.3 to FR-1.6, US-1)
  Roles, invitations, org switching and audit over HTTP against a
  SQLite substitute database. This proves use-case logic only; RLS
  accept/audit behaviour is CI-verified via Testcontainers and remains
  unverified locally.

  Scenario: Switch shows only the target organization
    Given a user who owns Org A and is an Analyst in Org B
    When the user switches to Org B
    Then the active organization is Org B with role Analyst
    And refresh keeps Org B active

  Scenario: Switch to a non-member organization is denied and audited
    Given a user who owns Org A only
    When the user tries to switch to another organization
    Then the membership response is 403 with code "tenant.forbidden"
    And a switch-denied audit row exists under Org A

  Scenario: Viewer cannot invite
    Given an organization with a Viewer member
    When the Viewer invites someone
    Then the membership response is 403 with code "auth.forbidden"
    And no invitation is pending

  Scenario: Invitation lifecycle joins with the invited role
    Given an organization owner
    When the owner invites an Analyst and that person accepts
    Then they are a member with role Analyst
    And the audit log records the invitation and acceptance
