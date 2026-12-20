# T4 — Roles, invitations, switch organization, audit

Status: APPROVED 2026-12-20 — user approved all six recommended
decisions (see "Open decisions" below, each marked RESOLVED);
implementation in progress under this change. Archive only after
CI verification + user review. Backlog task T4 in
`docs/task-backlog.md` (depends on T3; FR-1.3 to FR-1.6; done when
US-1 scenarios pass). T0–T3 are done and archived; runtime RLS is
CI-verified (GitHub Actions run 50643723645 on `11f8e86`). One
change per task under the OpenSpec discipline (user instruction
2026-12-20).

## Why

T2 mints tokens and T3 enforces tenant isolation, but access
management is still a stub: the role→permission map grants only
`adaccounts.read` (T3 decision 3, minimal scaffolding), a user
cannot invite anyone, cannot switch active organization (login
deterministically picks the earliest membership — the T2 rule T4
was always meant to replace), roles cannot be changed, members
cannot be removed, and nothing writes the audit log (FR-1.6).
Every later task assumes these exist: T5/T6 gate account connect
and sync on Admin, T8 builds the org-switch UI against the switch
endpoint, T12's MCP security tests lean on role enforcement.

T4 is also where the ADR-009 bootstrap story completes:
invitation-accept is the second membership write that must set
the OrganizationId session context server-side, after token
validation, because the org-only BLOCK predicate forbids
user-context membership writes. Getting that ordering wrong is a
privilege-escalation hole (self-insert as Owner), so the design
pins it explicitly.

## What changes

Per `docs/task-backlog.md` T4, `docs/prd.md` FR-1.3–FR-1.6 and
US-1, `docs/api-contract.md` Identity catalogue,
`docs/data-model.md` (Membership, Invitation, RefreshToken,
AuditLog), ADR-002/005/009:

- **Complete permission matrix** for every endpoint existing
  through T4, extending T3's `Permissions` map. Controllers
  declare a permission, never a role (T3 rule, FR-1.5). Future
  tasks add one constant + map entries per endpoint; the matrix
  in design §2 is the template.
- **Invitations** (FR-1.3): `POST
  /organizations/current/invitations` (Admin+), hashed single-use
  expiring token, accept at `POST /invitations/{token}/accept`
  (authenticated), plus list/revoke/resend for operability
  (catalogue addition, flagged in design §3). Email delivery is
  stubbed in v1 per data-model; the seam is decision 1.
- **Org switching** (FR-1.4, US-1): `POST
  /auth/switch-organization` re-validates membership server-side
  and returns a fresh token pair scoped to the target org.
  Refresh thereafter preserves the switched org (decision 5:
  persist active org on the refresh-token chain).
- **Member management** (FR-1.3): list members (Admin+), change
  role and remove member (Owner), last-Owner protection,
  self-demotion/self-removal rules, cross-tenant invisibility
  (identical 404, T3 pattern).
- **Audit log** (FR-1.6): append-only writes for invite, accept,
  revoke, role change, removal, switch (success and denied),
  login success; `GET /audit-logs` (Admin+) filterable and
  tenant-scoped. App-login INSERT+SELECT-only grant from T1 is
  the enforcement floor.
- **Bootstrap helper**: extend `IMembershipBootstrap` with the
  invitation-accept path only; keep it narrow and named rather
  than generalising into a tenant-context bypass (design §7).
- **Schema migration** (additive): `RefreshToken.OrganizationId`
  (nullable), `Invitation.RevokedUtc` + `InvitedByUserId`,
  filtered unique index for one pending invitation per
  (org, email). No RLS policy change; new columns on already
  protected/non-tenant tables as applicable.

Spec delta: a **new `membership-access` capability**, not an
extension of `identity`. Justification: identity records
authentication and org bootstrap (who you are); T4 is
authorization and membership lifecycle inside an organization
(what you may do, who else may join, who did what). Separate
capabilities keep each spec's verification story honest and
match how T3 split tenant-context from tenancy-rls. The one
identity-spec touchpoint — refresh preserving the switched org
— is specified as a membership-access requirement referencing
FR-1.4, so no identity delta is needed.

## Scope in

- Permission constants/map/policies for T4 endpoints; matrix
  tests proving every role × permission cell.
- Invitation create/list/revoke/resend/accept; token hashing,
  expiry (7 days, design §3), single-use, email-match on accept.
- Switch-organization; refresh-token active-org persistence and
  refresh-time membership/role re-validation.
- Members list, role change, removal; last-Owner and self rules.
- Audit writes + `GET /audit-logs`; audit action vocabulary.
- `GET /organizations/current` (Viewer+) — catalogue M1 row,
  needed by T8 shell; read-only.
- Architecture scans: no role checks in controllers, switch DTO
  is the single allow-listed tenant-id-bearing request, audit
  writes only through the audit writer.
- Tests: local SQLite-substitute suite + CI-only Testcontainers
  items, honestly separated (design §9).

## Scope out

- Connectors (T5), ingestion/sync (T6), analytics (T7).
- Frontend org-switch UI and guards (T8); this change is API only.
- `PATCH /organizations/current` (FR-5.4 anomaly sensitivity —
  lands with T10; catalogue row noted, not built here).
- Real email sending/SMTP, email verification, password reset —
  none are in the docs (checked: no FR for reset/verification;
  data-model says invitation email delivery is stubbed in v1).
- SSO/SAML/OIDC, MFA — not in docs, not built.
- Organization deletion (Owner capability in PRD role table, but
  no FR/endpoint in catalogue; deferred, needs its own design).
- MCP tool authorization (T12), account-connect/tool-call audit
  actions (vocabulary reserved; writers land in T5/T12).

## Forbidden shortcuts

- Never accept a tenant from body/query/route/header as trusted
  context. Switch-organization's target id is a *request* that is
  re-validated against membership; it never becomes context
  without that check, and no other DTO may carry a tenant id.
- Never write a Membership under user-only context; accept sets
  org session context server-side only after token validation
  (ADR-009). No `IgnoreQueryFilters`, no migrator connection, no
  RLS-policy weakening to make accept "easier".
- Never store or log a raw invitation/refresh token; hashes only.
  The raw invite token leaves the system exactly once, through
  the delivery seam (decision 1).
- Never check roles inline in controllers; permission policies
  only. Role-ceiling rules (who may grant Owner) live in use
  cases, tested, not in attributes.
- Never make audit writes best-effort for security mutations
  silently; failure behaviour is decision 4, implemented as
  decided and tested either way.
- Never weaken a gate to pass: last-Owner, email-match,
  single-use and expiry checks are acceptance criteria, not
  tuning knobs.

## Decisions (all six recommendations approved by user 2026-12-20)

1. **RESOLVED (recommended option): Invitation delivery seam.** (a) `IInvitationDelivery`
   interface; v1 implementation returns the accept link in the
   create response to the inviting Admin (data-model: delivery
   stubbed in v1) and never logs the token; *(recommended)*;
   (b) fake mailer writing to a local outbox table/file;
   (c) real SMTP from configuration now.
2. **RESOLVED (recommended option): Invite/grant role ceiling.** (a) Admin may invite/grant up
   to Admin; only Owner may invite or promote to Owner
   *(recommended)*; (b) Admin may invite Owner (PRD FR-1.3 does
   not distinguish; api-contract gates invite at Admin+ and
   role-change at Owner, which (a) matches in spirit).
3. **RESOLVED (recommended option): Token staleness on role change/removal.** (a) 15-minute
   access-token life is the staleness bound; refresh re-reads
   membership+role and fails for removed members; removal also
   revokes the member's refresh chains *(recommended)*;
   (b) per-request membership check (DB hit every request);
   (c) revocation denylist checked per request (needs Redis, T7).
4. **RESOLVED (recommended option): Audit-write failure behaviour.** (a) Audit row in the same
   transaction as the security mutation — if the audit write
   fails, the operation fails and rolls back *(recommended for
   invite/accept/role-change/remove/switch)*; login-success
   audit is same-transaction where an active org exists;
   (b) best-effort audit, operation proceeds, failure logged.
5. **RESOLVED (recommended option): Refresh active-org persistence.** (a) Add nullable
   `RefreshToken.OrganizationId`, set at login/switch/accept,
   carried through rotation; refresh re-validates membership
   and mints claims for that org *(recommended)*; (b) claims
   only — refresh keeps re-deriving earliest org (switch would
   silently revert on refresh: unacceptable); (c) separate
   user-preference row.
6. **RESOLVED (recommended option): Accept for a brand-new user.** (a) Register first, then
   authenticated accept; account email must match invitation
   email *(recommended — matches api-contract "Authenticated")*;
   (b) combined register+accept endpoint (new public surface,
   password set via invite token).

## Risks / threats to validity

- Invite token is a bearer credential: leak = join the org at
  the invited role. Mitigations: 256-bit random, SHA-256 hash at
  rest, 7-day expiry, single-use, email-match, revoke/resend
  invalidates predecessors. Residual: decision 1(a) shows the
  link to the inviter — acceptable for v1 stub, must change
  before real email exists.
- Switch endpoint is the one place a client names an org; a
  membership-check bug there is cross-tenant access. It gets
  dedicated negative tests + denied-attempt audit (US-1).
- Role staleness window (decision 3) means a demoted Admin
  keeps Admin claims up to 15 minutes. Stated, bounded, and
  refresh cannot extend it.
- Audit log is tenant-scoped: failed logins and no-org switch
  denials have no tenant to audit under; they are structured-
  logged only. FR-1.6 "login" is therefore audited on success
  (under active org), not on failure — flagged, not hidden.
- SQLite-substitute tests prove use-case logic only; RLS BLOCK
  behaviour on accept, append-only grant enforcement, and
  filtered-index behaviour are CI-only claims until a green run
  covers them.
