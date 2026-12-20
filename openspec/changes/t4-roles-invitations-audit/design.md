# T4 design — roles, invitations, switch, audit

Requirements: FR-1.3 (invite/assign role), FR-1.4 (switch; token
carries active OrganizationId + role), FR-1.5 (server-side role
enforcement), FR-1.6 (audit security-relevant actions); US-1
scenarios are the acceptance core. Builds on T2 identity
(15-min JWT `sub`/`org_id`/`role`, rotating hashed refresh,
ADR-009 bootstrap helper) and T3 tenant-context (claims-only
tenant, EF filter, session-context interceptor, permission
scaffolding, identical-404 rule). Decisions referenced as D1–D6
are the proposal's decisions, all six approved as recommended by
the user on 2026-12-20: D1 return-link delivery seam, D2 Admin
ceiling at Admin, D3 15-minute staleness + refresh re-validation,
D4 same-transaction fail-closed audit, D5 nullable
RefreshToken.OrganizationId, D6 register-then-accept.

## 1. Roles

Confirmed from docs: **Owner > Admin > Analyst > Viewer**
(prd.md role table; api-contract V/A/D/O with "a role includes
every role to its left"; data-model Membership.Role enum, already
in Domain). One role per user per org (`UX_Membership`); a user
may hold different roles in different orgs (agency case).

- Owner: everything, incl. role management (and org deletion —
  no endpoint in catalogue; out of scope).
- Admin: connect accounts (T5), invite users, configure
  alerts/budgets (later), read audit.
- Analyst: view data, run reports (T13), acknowledge alerts
  (T10), accept/reject recommendations (T16).
- Viewer: view dashboards and saved reports only.

## 2. Permission matrix (FR-1.5)

T3's `Permissions` map is extended, not replaced. Controllers
declare `[Authorize(Policy = Permissions.X)]`, never a role;
the handler reads role from `ITenantContext` (claims). New
permissions in T4, with the full through-T4 matrix:

| Permission | Endpoint(s) | V | A | D | O |
| --- | --- | :-: | :-: | :-: | :-: |
| `adaccounts.read` (T3) | GET /ad-accounts[/{id}] | ✓ | ✓ | ✓ | ✓ |
| `organizations.current.read` | GET /organizations/current | ✓ | ✓ | ✓ | ✓ |
| `members.read` | GET /organizations/current/members | | | ✓ | ✓ |
| `invitations.manage` | POST/GET /organizations/current/invitations, POST …/{id}/resend, DELETE …/{id} | | | ✓ | ✓ |
| `members.role.change` | PATCH /organizations/current/members/{userId} | | | | ✓ |
| `members.remove` | DELETE /organizations/current/members/{userId} | | | | ✓ |
| `audit.read` | GET /audit-logs | | | ✓ | ✓ |

Matches api-contract role column exactly (members list D,
invite D, role-change O, remove O, audit D). Analyst gains no
new T4 permission — correct per docs; its distinguishing
permissions arrive with T10/T13/T16.

Two endpoints are **authenticated-only, no permission policy**,
by necessity: `POST /auth/switch-organization` and `POST
/invitations/{token}/accept`. The caller may hold a no-org token
(no role claim) yet legitimately switch into / join an org;
authorization there is the membership/invitation check inside
the use case, not a role policy. `POST /organizations` and
`GET /me` stay as T2 built them.

How future tasks extend: add a constant, add map rows, declare
the policy, add a matrix test row. A scan asserts every
controller action carries either a permission policy or an
explicit authenticated/public marker from a named allow-list
(switch, accept, T2 auth endpoints, health) — a new endpoint
cannot silently ship ungated. Scan proven capable of failing on
a synthetic ungated action.

Role-ceiling rules are **not** permissions (they depend on the
target role, not just the caller): enforced in use cases (D2).

## 3. Invitations (FR-1.3)

Endpoints (api-contract + flagged additions):

- `POST /organizations/current/invitations` — Admin+
  (`invitations.manage`). Body: `email`, `role`. 201 with
  invitation id, email, role, expiry; accept link only via the
  delivery seam (D1).
- `GET /organizations/current/invitations` — Admin+ *(addition:
  catalogue has no list row; needed to revoke/resend by id and
  for T8 admin UI. Pending only by default.)*
- `POST /organizations/current/invitations/{id}/resend` —
  Admin+ *(addition)*: rotates the token (old link dies),
  resets expiry.
- `DELETE /organizations/current/invitations/{id}` — Admin+
  *(addition)*: revoke (sets `RevokedUtc`).
- `POST /invitations/{token}/accept` — authenticated
  (api-contract). Returns fresh token pair scoped to the joined
  org (like org creation), so the client lands in the new org.

Token: 256-bit random, base64url in the link; only SHA-256 hash
stored (`Invitation.TokenHash`, existing column). Expiry 7 days
(matches refresh-token lifetime; docs don't specify — stated
here as the design value). Single-use: accept stamps
`AcceptedUtc` in the same transaction as the membership insert;
reuse → 409 `invitation.already_accepted` (or generic invalid —
see error table; reuse of an accepted token is not a secret
worth protecting once spent, but the response must not confirm
org/email to a non-member: accept requires authentication and
email match first, so detail is safe).

Rules:
- **Ceiling (D2 recommended):** Admin may invite Viewer/Analyst/
  Admin; only Owner may invite Owner. Violation → 403
  `auth.forbidden`.
- Inviting an existing member → 409 `invitation.already_member`.
- One pending invitation per (org, normalized email): re-invite
  while pending → 409 `invitation.already_pending` (use resend).
  Enforced by filtered unique index (schema §8) plus use-case
  check for a clean error.
- Email normalized (trim + lowercase) at invite and compared
  against the authenticated account's email at accept.
  Wrong-email accept → 403 `invitation.email_mismatch`, token
  not consumed, attempt audit-logged under the invitation's org
  with actor = caller (they proved possession of the link; the
  org's admins should see it).
- Expired → 410 `invitation.expired`; revoked/unknown token →
  404 `invitation.not_found` (indistinguishable).
- Accept when already a member (e.g. joined via another invite)
  → 409 `invitation.already_member`, token consumed? No — left
  to expire/revoke; membership already exists, nothing to grant.

Accept flow ordering (ADR-009, the critical sequence):
1. Authenticate caller (any token, org or not).
2. Look up invitation by token hash. Invitation is tenant-owned
   and the caller has no context for that org yet — lookup goes
   through the bootstrap helper's new named path (§7), which
   reads by hash without tenant context via a dedicated
   connection whose session context is set server-side **only
   after** the hash matches a row... see §7 for how this avoids
   a general bypass.
3. Validate: not accepted/revoked/expired, email matches caller,
   caller not already member.
4. In one transaction under server-set OrganizationId session
   context (= invitation's org): insert Membership with invited
   role, stamp `AcceptedUtc`, write audit row.
5. Mint token pair scoped to the org; refresh chain records the
   org (D5).

User-only context never writes Membership at any step; the
org-only BLOCK predicate is the backstop, CI-tested (§9).

Delivery seam (D1): `IInvitationDelivery.DeliverAsync(invitation,
rawToken)` in Application; v1 implementation returns the accept
link to the inviter in the create/resend response
(`acceptUrl` field, Development-and-v1-stub behaviour documented
in README) and logs only invitation id + org + role — never the
token or link. SMTP implementation later replaces the class,
not the call sites. If D1(b/c) is chosen instead, the response
drops `acceptUrl`.

New-user accept (D6 recommended): register first (T2 endpoint),
then accept authenticated. The accept link landing page (T8)
routes unauthenticated visitors to register/login, preserving
the token. No combined endpoint, no password-via-invite.

## 4. Org switching (FR-1.4, US-1)

`POST /auth/switch-organization`, authenticated. Body:
`organizationId` — the **single allow-listed tenant-id-bearing
DTO** in the system. It is a request, not context: the use case
re-validates that a Membership (caller, target org) exists,
reading memberships under UserId context via the bootstrap
helper (own rows only, ADR-009). The T3 DTO scan gains this one
named exception; any other tenant field still fails the build.

- Member → 200, new access token (`org_id` = target, `role` =
  membership role there) + rotated refresh token recording the
  target org (D5). Previous refresh token is rotated out
  (normal reuse rules apply). Audit `organization.switched`
  under the **target** org.
- Non-member → **403 `tenant.forbidden`** and the attempt is
  audited (US-1 verbatim: "I get 403 and the attempt is
  audited"). Audit placement: under the caller's *current*
  active org if the token has one (target org id in DetailJson);
  never under the target org — an attacker must not write into
  a victim tenant's audit log. No-org caller → structured log
  only (no tenant to audit under; §6). Note the deliberate
  difference from resource access (identical 404): switching is
  an explicit org-naming action and US-1 specifies 403; org ids
  are unguessable GUIDs, so existence leak is negligible.
- Switching to the already-active org: allowed, idempotent
  re-mint (fresh role claims — also the manual cure for role
  staleness).

Refresh after switch (D5 recommended): `RefreshToken` gains
nullable `OrganizationId`. Login sets it to the chosen active
org (earliest-membership rule unchanged for initial login),
switch/accept/org-create set it to that org, rotation carries
it forward. On refresh: re-read membership (user, recorded
org) under UserId context; if membership gone → 401
`auth.invalid_refresh_token` and chain revoked (removed member
cannot refresh back in); if role changed → new access token
carries the **current** role. Null org (zero-membership login)
refreshes to a no-org token as today. This also fixes T2's
known wart: refresh no longer re-derives earliest org.

Staleness (D3 recommended): access tokens are stateless; a role
change/removal takes effect at next refresh or switch, ≤15
minutes. Removal additionally revokes all the member's refresh
chains immediately, so the window cannot be extended. No
denylist, no per-request DB check in T4; revisit if a future
requirement demands instant revocation (Redis arrives T7).

## 5. Member management (FR-1.3)

- `GET /organizations/current/members` — Admin+. Lists members
  of the caller's org only (EF filter + explicit org predicate
  in use case, T3 Membership-union caution: "members of this
  org" must filter `OrganizationId == context org`, because the
  dual filter alone would also return the caller's memberships
  elsewhere). Fields: userId, email, displayName, role,
  joinedUtc if available (Membership has no CreatedUtc column —
  omit rather than invent; adding one is a schema change not in
  docs, skipped).
- `PATCH /organizations/current/members/{userId}` — Owner.
  Body: `role`. Rules: target must be a member of caller's org
  (else identical 404); demoting the **last Owner** → 409
  `membership.last_owner`; self-demotion allowed only if
  another Owner remains (same rule, no special case); promoting
  to Owner is Owner-only by endpoint gating already (D2
  consistent). No-op role change → 200, no audit row (nothing
  changed) — or audit anyway? Design: no audit for no-op,
  stated here so tests pin it.
- `DELETE /organizations/current/members/{userId}` — Owner.
  Rules: member of caller's org else identical 404; removing
  last Owner → 409 `membership.last_owner`; self-removal
  allowed if another Owner remains; removal revokes the
  target's refresh chains (all orgs? Chains are per-login, org
  recorded per D5 — revoke chains whose recorded org is this
  org, plus legacy null-org chains cannot be attributed, so
  revoke **all** the user's chains: removal is a security
  action, forcing re-login everywhere is the safe failure).
  Access token staleness ≤15 min per D3.
- Cross-tenant: a userId who is a member of another org but not
  caller's → identical 404 to a nonexistent userId. The
  Membership dual filter must not leak: use-case predicate on
  org is mandatory and tested with caller-in-both-orgs setups.

Concurrency: last-Owner check and write in one transaction;
two Owners demoting each other simultaneously — serializable
isolation or an update-lock read of the org's Owner rows inside
the transaction. Design: transaction with `UPDLOCK` on the
org's membership rows (SQL Server); SQLite substitute tests
cover the sequential rule only, race case is CI-only (§9).

## 6. Audit log (FR-1.6)

`AuditLog` exists (T1): OrganizationId, UserId (nullable),
Action, Target, DetailJson, CorrelationId, CreatedUtc.
Append-only: app login has INSERT+SELECT only (T1 grant,
CI-verified); no update/delete code paths, scan-enforced.

Actions written in T4 (vocabulary reserved for later tasks):
`invitation.created`, `invitation.resent`, `invitation.revoked`,
`invitation.accepted`, `invitation.accept_denied` (email
mismatch), `member.role_changed`, `member.removed`,
`organization.switched`, `organization.switch_denied`,
`auth.login_succeeded`. Reserved, writers later:
`adaccount.connected` (T5, FR-1.6 "account connect"),
`report.tool_called` (T12, FR-1.6 "tool call").

Capture: actor UserId, org = context/target org per §3–§4,
Target = stable identifier (invitation id, member userId, org
id), DetailJson = small structured facts (old/new role, invited
email+role, IP address — no IP column exists, DetailJson carries
`ip`), CorrelationId from the request. Never tokens, passwords,
or raw invite links in DetailJson.

Failure behaviour (D4 recommended): audit insert in the **same
transaction** as the mutation for invite/accept/revoke/role-
change/remove/switch; audit failure rolls the operation back
(fail-closed: no unaudited security change). Login-success audit
written when an active org exists; login failure and no-org
events have no tenant row to attach to → structured log only
(flagged in proposal risks; FR-1.6 satisfied for tenant-scoped
actions, honestly partial for pre-tenant ones).

Read: `GET /audit-logs` — Admin+ (`audit.read`), tenant-scoped
by EF filter + RLS, filters `action`, `actorUserId`, `from`,
`to`, standard pagination envelope (api-contract conventions).
Newest first. No export in T4.

Audit writer: single `IAuditWriter` in Application, implemented
in Infrastructure over the ambient DbContext/transaction;
architecture scan: `AuditLog` entity referenced only by writer,
read use case, and EF configuration (proven capable of failing).

## 7. Bootstrap helper scope

`IMembershipBootstrap` stays narrow and named; T4 adds exactly
two methods, no generalisation into a context-free data door:

- `FindInvitationByTokenHashAsync(hash)` — the accept lookup.
  Invitation is org-only RLS: without org context the row is
  invisible, but we don't know the org until we read the row.
  Resolution: dedicated connection, session context unset,
  query by token hash — this returns zero rows under RLS, so
  that alone cannot work. Design therefore: the lookup runs on
  the bootstrap connection with a **server-side, hash-keyed**
  path — implementation must not use the migrator login or
  disable RLS. Options evaluated: (i) store a non-tenant
  `InvitationTokenIndex` (hash → invitation id + org id) written
  at invite time under org context, readable without tenant
  context (non-tenant table, like RefreshToken); accept reads
  index, then sets org context server-side and re-reads the
  real Invitation row under RLS for validation. (ii) SECURITY
  DEFINER-style stored procedure owned by migrator returning
  org id for a hash. **Design picks (i)**: no privileged
  procedure, index contains no email/role, hash-only, deleted on
  revoke and replaced on resend in the same transaction; retained
  after accept until expiry so token reuse resolves to 409
  already_accepted (spec scenario) rather than indistinguishable
  404 (implementation clarification, 2026-12-20).
  This is a schema addition beyond docs — flagged as deviation
  with reason (ADR-009 makes the naive lookup impossible under
  RLS; docs don't address it). If the user prefers (ii), shape
  changes but accept ordering in §3 does not.
- `AcceptInvitationAsync(...)` — the §3 step-4 transaction
  under server-set org context (mirrors
  `CreateOrganizationWithOwnerAsync`).

Everything else (login memberships, org create) unchanged.
Session-context ordering from T3 preserved: ambient scope
before connection open; accept/switch mint new tokens rather
than mutating context mid-request; a switched token is used by
the *next* request with its own scope/DbContext.

## 8. Schema changes (one additive migration)

- `RefreshToken.OrganizationId uniqueidentifier NULL` (D5; no
  FK to Organization — RefreshToken is non-tenant, and a
  composite tenant FK would misclassify it; plain nullable
  column, integrity via use-case re-validation).
- `Invitation.RevokedUtc datetime2 NULL`,
  `Invitation.InvitedByUserId uniqueidentifier NULL` (audit/
  display; nullable for rows predating T4 — none exist, but
  additive-safe).
- Filtered unique index `UX_Invitation_Pending` on
  `(OrganizationId, Email)` WHERE `AcceptedUtc IS NULL AND
  RevokedUtc IS NULL`. Email stored normalized.
- `InvitationTokenIndex` table (§7): TokenHash (PK), InvitationId,
  OrganizationId, ExpiresUtc. Non-tenant, no RLS (like
  RefreshToken); contains hashes only.
- No RLS policy changes; AuditLog/Invitation/Membership already
  protected. Offline migration script regenerated like T1.

## 9. Test plan (honest split)

Local (SQLite substitute — use-case/endpoint logic only):
- Permission matrix: every role × permission cell; ungated-
  endpoint scan + synthetic-violation proof; controller role-
  check scan.
- Invitations: create/ceiling/already-member/already-pending,
  accept happy path, reuse, expired, revoked, wrong-email
  (token unconsumed), already-member accept, resend kills old
  token, raw token absent from DB/logs/responses except D1 seam.
- Switch: member switch mints correct claims; non-member 403 +
  audit row under caller's org; refresh preserves switched org;
  refresh after removal 401 + chain revoked; refresh after
  demotion carries new role.
- Members: list scoping (caller in two orgs), role change,
  last-Owner demote/remove 409, self-removal with/without
  second Owner, cross-tenant userId identical 404.
- Audit: each action writes exactly one row with actor/org/
  correlation; audit-failure rolls back mutation (D4, fault
  injection); GET /audit-logs scoping + filters + pagination;
  Viewer/Analyst 403.
- US-1 scenarios as Reqnroll specs (switch isolation, denied
  switch audited, Viewer invite/connect rejected — connect
  itself is T5, invite rejection proves the role gate here).
- Bootstrap: accept never writes Membership under user-only
  scope (app-layer throw, T3 rule).

CI-only (Testcontainers, real SQL Server — UNVERIFIED until a
green run covers them):
- Accept transaction under RLS: membership insert succeeds with
  server-set org context, fails under user-only context (BLOCK
  predicate); invitation row invisible before context set.
- AuditLog UPDATE/DELETE as app login still denied with T4
  writer in place; audit rows invisible cross-tenant.
- Filtered unique index rejects second pending invitation.
- Last-Owner race: concurrent demotions leave ≥1 Owner.
- Migration applies cleanly on the T1 schema; compose smoke
  still green; CI step summaries show exact counts.

## 10. Acceptance criteria (mapped)

- US-1: member of A+B switches to B → only B data (ad-accounts
  probe); A-only user switches to B → 403 + audit; Viewer in B
  invite attempt → 403.
- FR-1.3: Admin invites Analyst, accept joins with Analyst role;
  Admin inviting Owner → 403 (D2); Owner inviting Owner works.
- FR-1.4: switch + refresh keeps org and current role.
- FR-1.5: matrix tests green; no ungated endpoint.
- FR-1.6: invite/accept/role-change/remove/switch/login-success
  each produce an audit row readable by Admin+, invisible to
  other tenants and to Viewer/Analyst.
- Security cases: token reuse, expired, revoked, wrong-email,
  removing/demoting last Owner, switching to non-member org,
  removed member's refresh, demoted member's refresh role.
