# membership-access Specification

## Purpose
Roles, permission matrix, invitations, organization switching, member management, and same-transaction audit logging (T4).

## Requirements

### Requirement: Permission matrix gates every endpoint (FR-1.5)

Every endpoint SHALL declare a named permission policy (never an
inline role check) granted per the role matrix Owner > Admin >
Analyst > Viewer, or appear on the named authenticated/public
allow-list (switch, invitation accept, T2 auth, health). An
architecture test SHALL fail on an ungated endpoint.

#### Scenario: Viewer cannot invite

- **WHEN** a Viewer token calls `POST
  /organizations/current/invitations`
- **THEN** the response is 403 `auth.forbidden` and no
  invitation is created (US-1)

#### Scenario: Ungated endpoint fails the build

- **WHEN** a controller action is added with neither a
  permission policy nor an allow-list marker
- **THEN** the architecture test fails, naming the action
  (proven capable of failing on a synthetic violation)

### Requirement: Invitations are hashed, expiring, single-use (FR-1.3)

Admins and Owners SHALL invite by email with a role; only an
Owner SHALL invite an Owner. The raw token SHALL be shown once
through the delivery seam and stored only as a hash, expiring
in 7 days, single-use, with at most one pending invitation per
organization and email.

#### Scenario: Invite and accept

- **WHEN** an Admin invites an Analyst and that person accepts
  authenticated with the invited email
- **THEN** they become a member with role Analyst and receive
  tokens scoped to the organization

#### Scenario: Admin cannot invite an Owner

- **WHEN** an Admin creates an invitation with role Owner
- **THEN** the response is 403 and no invitation is created

#### Scenario: Token reuse, expiry and revocation fail

- **WHEN** an accepted, expired or revoked invitation token is
  presented
- **THEN** accept fails (409/410/404 respectively) and no
  membership is created or changed

#### Scenario: Wrong-email accept is denied and audited

- **WHEN** an authenticated user whose email differs from the
  invitation email presents the token
- **THEN** the response is 403, the token remains unconsumed,
  and an `invitation.accept_denied` audit row is written

### Requirement: Accept writes membership only under server-set org context (ADR-009)

Invitation accept SHALL validate the token before any tenant
context exists, then insert the Membership, stamp acceptance
and write audit in one transaction under an OrganizationId
session context set server-side to the invitation's
organization. User-only context SHALL never write a Membership.

#### Scenario: Accept under real RLS

- **WHEN** accept runs against real SQL Server
- **THEN** the membership insert succeeds under the server-set
  org context, and the same insert under user-only context is
  blocked by the org-only BLOCK predicate (CI-verified via
  Testcontainers; UNVERIFIED locally)

### Requirement: Switch organization re-validates membership (FR-1.4, US-1)

`POST /auth/switch-organization` SHALL return a fresh token
pair scoped to the target organization only if the caller is a
member; the named organization id is a request to validate,
never trusted context. Non-members SHALL get 403 and the
attempt SHALL be audited under the caller's current org.

#### Scenario: Switch shows only the target org

- **WHEN** a member of Orgs A and B switches to B and calls a
  tenant endpoint
- **THEN** only Org B data is returned, with B's role in claims

#### Scenario: Switch to a non-member org is denied and audited

- **WHEN** a member of Org A only requests a switch to Org B
- **THEN** the response is 403 `tenant.forbidden`, no B-scoped
  token is minted, and a switch-denied audit row exists under
  Org A (never under B)

### Requirement: Refresh preserves active org and current role (FR-1.4)

The refresh-token chain SHALL record the active organization;
refresh SHALL re-validate membership and mint claims with the
current role. A removed member's refresh SHALL fail and revoke
the chain. Access-token role staleness SHALL be bounded by the
15-minute token lifetime.

#### Scenario: Refresh after switch keeps the org

- **WHEN** a user switches to Org B and later refreshes
- **THEN** the new access token still carries Org B, not the
  earliest-membership org

#### Scenario: Removed member cannot refresh back in

- **WHEN** a removed member presents their refresh token
- **THEN** the response is 401 and the chain is revoked

#### Scenario: Demotion applies at refresh

- **WHEN** an Admin is demoted to Viewer and refreshes
- **THEN** the new access token carries role Viewer

### Requirement: Member management protects the last Owner (FR-1.3)

Owners SHALL change roles and remove members of their own
organization; Admins SHALL list members. Demoting or removing
the last Owner SHALL be rejected. A userId outside the caller's
organization SHALL return the same 404 as a nonexistent one.

#### Scenario: Last Owner cannot be demoted or removed

- **WHEN** the sole Owner is demoted or removed (including
  self-demotion/self-removal)
- **THEN** the response is 409 `membership.last_owner` and the
  membership is unchanged

#### Scenario: Cross-tenant member id is indistinguishable

- **WHEN** an Owner requests role change for a user who belongs
  only to another organization, and separately a random id
- **THEN** both responses are identical 404 problem details

### Requirement: Security actions are audit-logged append-only (FR-1.6)

Invite, resend, revoke, accept, accept-denied, role change,
removal, switch, switch-denied and login success SHALL each
write one audit row (actor, org, target, correlation id) in
the same transaction as the action, so an audit failure rolls
the action back. Audit rows SHALL be readable only by Admin+
of that organization and never updated or deleted.

#### Scenario: Role change is audited atomically

- **WHEN** an Owner changes a member's role
- **THEN** exactly one `member.role_changed` audit row records
  actor, target, old and new role; if the audit write fails,
  the role is unchanged

#### Scenario: Audit trail is tenant-scoped and Admin-only

- **WHEN** an Admin lists audit logs, and a Viewer of the same
  org and an Admin of another org try
- **THEN** the Admin sees only their org's rows; the Viewer
  gets 403; the other org's rows are never returned
