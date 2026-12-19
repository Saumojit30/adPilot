# T2 — Authentication and organizations

Status: DRAFT proposal, written 2026-12-20. Proposal only, no code.
First change under the OpenSpec discipline (user instruction
2026-12-20: proposal before code, one change per task,
`openspec validate --all` gate). Awaiting user approval and the open
decisions below before any implementation. Backlog task T2 in
`docs/task-backlog.md`; depends on T1 (done, runtime RLS unverified
pending CI).

## Why

AdPilot has a schema and tenant isolation design but nobody can sign
in: there is no register/login, no token, no organization creation.
Every later task needs an authenticated caller carrying an
organization and role — T3 tenant-context plumbing consumes the
claims T2 mints, T4 invitations/switching builds on the membership
rows T2 creates, and the Vue shell (T8) needs a real login. T2 is
also where the ADR-009 bootstrap rules stop being theory: login must
read memberships under UserId session context, and organization
creation must set the OrganizationId context server-side before
inserting the Owner membership. Getting these two paths right is the
riskiest part of the task, ahead of the endpoints themselves.

## What changes

Endpoints exactly as `docs/api-contract.md` (base `/api/v1`), FR-1.1
and FR-1.2:

- `POST /auth/register` — create a user (email, password, display
  name); password validated and hashed; duplicate email rejected.
- `POST /auth/login` — verify credentials, return access + refresh
  tokens plus user, active organization and memberships (contract
  example shape). Generic 401 on wrong credentials; rate-limited to
  5 attempts/minute per IP+email.
- `POST /auth/refresh` — rotate the refresh token, return a new pair;
  reuse of a rotated-out token revokes the whole chain (ADR-005).
- `POST /auth/logout` — revoke the current refresh token.
- `POST /organizations` — create Organization + Owner Membership in
  one transaction; return tokens scoped to the new organization.
- `GET /me` — current user, active organization, role, all
  memberships.

Token design per ADR-005 and architecture §3: JWT access token,
15 minutes, claims `sub`, `org_id`, `role`; refresh token random
256-bit, stored only as a hash, 7 days, rotated on every use with
`ReplacedById` chain and reuse detection. Signing key and lifetimes
from configuration; nothing secret in the repo; passwords and tokens
never logged. Errors are problem details with stable codes
(`auth.invalid_credentials`, `validation.failed`, …). Tenant is never
read from any request field.

Layering: use cases + DTOs + interfaces (password hasher, token
service) in Application; EF/JWT/hashing implementations in
Infrastructure; controllers + auth middleware wiring in Api; Domain
unchanged except possibly invariants. FluentValidation on request
DTOs (architecture §3).

## Scope

In scope: the six endpoints above, JWT bearer authentication wiring
in the Api host, password hashing, refresh-token lifecycle, login
rate limiting, the two ADR-009 bootstrap paths (membership read under
UserId context at login/`/me`; org-context set server-side on
organization creation), Reqnroll + unit + integration tests per
design.md, docs/README status updates.

Out of scope (later tasks, named so they are not silently absorbed):

- Invitations, role changes, member management, switch-organization,
  audit log writes (T4, FR-1.3–FR-1.6). Note `GET /me` returns all
  memberships, but switching active org is T4.
- `ITenantContext`, EF global query filter, session-context
  connection interceptor, permission policies (T3, NFR-1/FR-1.5).
  T2 includes only the minimal session-context handling its own
  bootstrap paths need (design.md §5) — T3 generalises it.
- Email verification, password reset, MFA, external IdP/OAuth —
  not in the PRD v1 at all.
- Frontend login screens (T8); MCP report tokens (T12, separate
  audience).

## Threats to validity / risks

- **Offline test substitute masking bootstrap bugs.** No SQL Server
  on the dev VM means the ADR-009 paths (UserId-context membership
  read, org-context bootstrap write) cannot be exercised against
  real RLS locally. A local substitute (design.md §6) can prove
  endpoint/token logic but proves nothing about session context,
  predicate behaviour, or pooled-connection leakage. Those scenarios
  are CI-only and must stay labelled unverified until CI runs —
  the exact failure mode is shipping T2 believing bootstrap works
  because SQLite said so.
- **Refresh-token reuse false positives.** Reuse detection revokes
  the whole chain; a client that retries a refresh concurrently
  (two tabs, flaky network) can look like theft and log the user
  out everywhere. That is the specified behaviour (pack T2), but
  the design must make the race window explicit and tests must pin
  the semantics, not discover them in T8.
- **Signing-key management.** A symmetric key in configuration is
  only as safe as its storage: dev user-secrets/env locally, Key
  Vault on Azure (NFR-2). Key rotation invalidates all access
  tokens (15-minute blast radius, acceptable) — but if the same key
  later signs MCP report tokens (T12), rotation and audience
  separation need revisiting then, not by accident.
- **Login user-enumeration and timing.** Generic error message is
  specified; response timing (hash verify only when user exists)
  can still leak account existence. Design includes a dummy-hash
  verify path; rate limiting is per IP+email, which does not stop
  distributed credential stuffing — accepted for v1, stated plainly.
- **Active-organization choice at login is underspecified.** The
  contract returns one `activeOrganization`, but a user may have
  zero or many memberships and switching is T4. The deterministic
  rule chosen now becomes de-facto behaviour T4/T8 inherit; it is
  surfaced as an open decision below rather than buried in code.

## Acceptance criteria

Pack T2 acceptance, as scenarios in `specs/identity/spec.md`:
register + login returns tokens and `/me` shows the user; wrong
password → generic 401; refresh rotates and the old token stops
working; reuse of an old refresh token → 401 and whole chain
revoked; weak password → 400 with field error; create organization
→ caller is Owner and new token carries its `org_id`; expired access
token → 401. Plus: build 0 warnings/errors, unit + Reqnroll suites
green locally with exact counts, integration scenarios written and
skipping-with-reason locally / running in CI, `openspec validate
--all` passes, README/docs status updated, honest unverified list.

## Open decisions for the user

Recommendations are in design.md; none are silently decided.

1. **Password hasher:** framework `PasswordHasher` (PBKDF2) vs
   Argon2id package. Recommendation: framework hasher for T2.
2. **Local test database:** EF Core SQLite in-memory for
   WebApplicationFactory API tests vs unit/fakes only locally with
   all DB scenarios CI-only. Recommendation: SQLite, with explicit
   non-claims about RLS.
3. **Active organization at login** when the user has zero or many
   memberships. Recommendation: zero → token without `org_id`
   (only `/me` + create-org usable); many → deterministic pick
   (earliest organization) until T4 switching.
4. **JWT signing:** symmetric HS256 from configuration vs asymmetric
   RS256. Recommendation: HS256 for v1 single-issuer, revisit at T12.

Approve as drafted (with decisions), or redirect. No code starts
before approval.
