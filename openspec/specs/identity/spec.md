# identity Specification

## Purpose
Authentication and organization bootstrap (T2, archived 2026-12-20):
register/login/refresh/logout, organization creation, and `GET /me`,
with JWT access tokens and rotating hashed refresh tokens. Real-SQL-
Server bootstrap behaviour under ADR-009 RLS is CI-verified (GitHub
Actions run 50643723645 on commit 11f8e86, both jobs success); local
SQLite-substitute tests prove endpoint/token logic only.

## Requirements

### Requirement: Register and sign in with email and password (FR-1.1)

The system SHALL allow a person to register with email, password and
display name, and to sign in with email and password, receiving a
short-lived JWT access token (15 minutes, claims `sub`, `org_id`,
`role`) plus a rotating refresh token (7 days, stored hashed).
Passwords SHALL be stored only as modern password hashes (NFR-2) and
never logged; neither SHALL tokens.

#### Scenario: Register then login

- **WHEN** a new email registers with a valid password and then logs
  in with the same credentials
- **THEN** login returns access and refresh tokens, and `GET /me`
  with the access token shows that user

#### Scenario: Weak password is rejected

- **WHEN** registration presents a password failing the password
  policy
- **THEN** the response is 400 `validation.failed` with a field error
  for the password, and no user is created

#### Scenario: Duplicate email is rejected

- **WHEN** registration presents an email that already has an
  account
- **THEN** the response is 409 and no second account is created

#### Scenario: Wrong credentials get a generic 401

- **WHEN** login presents a wrong password, or an email with no
  account
- **THEN** both cases return the identical 401
  `auth.invalid_credentials` problem-details body, revealing neither
  which field was wrong nor whether the account exists

#### Scenario: Login is rate-limited

- **WHEN** more than 5 login attempts arrive within a minute for the
  same IP and email
- **THEN** further attempts return 429 `auth.rate_limited` until the
  window passes

### Requirement: Refresh tokens rotate with reuse detection (FR-1.1, ADR-005)

The system SHALL rotate the refresh token on every use, storing only
hashes and linking each token to its replacement. Presenting an
already-rotated token SHALL be treated as reuse: the request fails
and every token in the chain is revoked. Logout SHALL revoke the
presented refresh token.

#### Scenario: Refresh rotates the pair

- **WHEN** a valid refresh token is presented to `POST /auth/refresh`
- **THEN** a new access+refresh pair is returned and the presented
  refresh token no longer works

#### Scenario: Reuse revokes the whole chain

- **WHEN** an already-rotated refresh token is presented again
- **THEN** the response is 401, and every token descended from it —
  including the current one — is revoked

#### Scenario: Logout revokes the refresh token

- **WHEN** a signed-in user logs out presenting their refresh token
- **THEN** that refresh token can no longer be used to obtain new
  tokens

#### Scenario: Expired access token is rejected

- **WHEN** a request presents an access token past its 15-minute
  lifetime
- **THEN** the response is 401 and no data is returned

### Requirement: Create an organization and become its Owner (FR-1.2)

The system SHALL allow any authenticated user to create an
organization, becoming its Owner, with the Organization and Owner
Membership created in one transaction. The response SHALL include
tokens scoped to the new organization (`org_id` claim, role Owner).
The organization id SHALL be generated server-side and the
OrganizationId session context set server-side for the membership
write (ADR-009 bootstrap rule); no tenant value is accepted from the
request.

#### Scenario: Create organization

- **WHEN** an authenticated user creates an organization
- **THEN** they are its Owner, `GET /me` lists the membership with
  role Owner, and the returned access token carries the new
  organization's `org_id`

#### Scenario: User with no organization can still create one

- **WHEN** a newly registered user with zero memberships logs in
- **THEN** the token carries no `org_id`, `activeOrganization` is
  null, and `POST /organizations` still succeeds

### Requirement: Membership bootstrap respects dual-predicate RLS (ADR-009)

At login and `GET /me`, the system SHALL read the user's memberships
under UserId session context only (set after password verification),
so the dual FILTER predicate returns exactly that user's rows.
Membership writes SHALL occur only under a server-set OrganizationId
session context. These behaviours are proven against real SQL
Server in CI; local substitute-database tests do not verify them.

#### Scenario: Login sees exactly own memberships

- **WHEN** a user belonging to organizations A and B logs in
- **THEN** the response lists memberships for A and B with their
  roles, and no other organization's members (CI-verified against
  real RLS; unverified locally)

#### Scenario: Active organization is deterministic

- **WHEN** a user with several memberships logs in repeatedly
- **THEN** the same active organization is chosen each time by the
  documented rule until switch-organization exists (T4)
