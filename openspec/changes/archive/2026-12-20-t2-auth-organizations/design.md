# T2 design — authentication and organizations

Source of truth: `docs/api-contract.md` (identity endpoints +
examples), `docs/architecture.md` §3 + ADR-005 + ADR-009,
`docs/prd.md` FR-1.1/FR-1.2, US-1/US-2, pack task T2. This design
states what T2 builds, what it deliberately defers to T3/T4, and how
it is tested given no SQL Server on the development VM.

## 1. Endpoints and shapes

Base path `/api/v1`, JSON camelCase, problem-details errors with
stable `code` (api-contract conventions).

| Endpoint | Auth | Behaviour |
| --- | --- | --- |
| `POST /auth/register` | Public | Validate email/password/displayName; hash password; create AppUser; 201. Duplicate email → 409 `auth.email_taken` (generic enough not to confirm more than registration itself reveals). No tokens returned; client logs in. |
| `POST /auth/login` | Public, rate-limited | Verify credentials; on success mint access + refresh pair and return contract shape: `accessToken`, `refreshToken`, `expiresInSeconds: 900`, `user`, `activeOrganization`, `memberships[]`. Wrong email or password → 401 `auth.invalid_credentials`, identical body either way. |
| `POST /auth/refresh` | Public (refresh token is the credential) | Look up by token hash; rotate (see §3); return new pair scoped to the same active organization as the chain was minted for — see §4. |
| `POST /auth/logout` | Bearer | Revoke the presented refresh token (idempotent; unknown/already-revoked still 204). Access token remains valid until expiry (15 min) — stated, standard for stateless JWT. |
| `POST /organizations` | Bearer (any authenticated user, incl. no-org token) | Create Organization (name, reportingCurrency, sensitivity default Medium) + Owner Membership in one transaction; return 201 with organization and a fresh token pair scoped to it. |
| `GET /me` | Bearer | Current user, active organization + role (from token claims, cross-checked against membership), all memberships with org names/roles. |

Request DTOs validated with FluentValidation: email format, password
rules (min length 10, mixed case + digit — final rule set pinned in
tests), display name / org name length caps, currency is a 3-letter
code. Validation failures → 400 `validation.failed` with field
errors. Unknown JSON fields ignored; no endpoint accepts a tenant,
user or role field from the client.

## 2. Password hashing — decision 1 RESOLVED: framework PBKDF2 (approved 2026-12-20)

Options: (a) framework `PasswordHasher<AppUser>` (PBKDF2-HMAC-SHA256,
versioned format, iteration count upgradeable, from
Microsoft.Extensions.Identity.Core); (b) Argon2id via a third-party
package (memory-hard, OWASP-preferred, but a new dependency to pin,
tune parameters for, and defend).

**Recommendation: (a) framework hasher for T2.** NFR-2 requires "a
modern algorithm", which PBKDF2 at current framework defaults
satisfies; the versioned hash format allows rehash-on-login upgrades
later, including a future move to Argon2id without a flag day. One
less third-party package in the most security-sensitive path, and
the interview answer ("framework hasher, upgrade path via rehash")
is clean. If the user prefers Argon2id as a deliberate talking
point, it slots behind the same `IPasswordHasher` interface in
Application — the decision is reversible either way, which is why it
is safe to start with (a).

Login timing: when the email does not exist, verify the presented
password against a precomputed dummy hash so response time does not
reveal account existence.

## 3. Tokens (ADR-005)

Access token: JWT, 15-minute lifetime, claims `sub` (user id),
`org_id` + `role` (absent when the user has no active organization,
see §4), `iss`/`aud`/`exp`/`iat`/`jti`. Validated by JwtBearer
middleware in Api: signature, issuer, audience, lifetime with small
clock skew (≤ 60 s). Expired or invalid → 401 problem details.

Signing — decision 4 RESOLVED (approved 2026-12-20): **HS256 with a ≥256-bit key from
configuration** (`Auth:SigningKey`, user-secrets/env locally, Key
Vault on Azure) recommended for v1: single issuer, single audience,
no key-distribution problem yet. RS256 only earns its complexity
when another service must verify without being able to mint — that
arrives with MCP report tokens (T12, separate `aud: mcp`), at which
point the choice is revisited deliberately. Startup fails fast with
a clear error if the key is missing/short in non-Development;
Development gets an explicit, obviously-labelled dev key via
user-secrets, never committed. Lifetimes also from configuration
(`Auth:AccessTokenMinutes`, `Auth:RefreshTokenDays`) with ADR-005
defaults.

Refresh token: 256-bit random (cryptographic RNG), opaque,
base64url-encoded for transport, stored only as SHA-256 hash in
RefreshToken.TokenHash with ExpiresUtc = now + 7 days. Rotation on
every use: presented token gets RevokedUtc set and ReplacedById
pointing at its successor, in one transaction. Reuse detection: if
a token that already has ReplacedById (or RevokedUtc via rotation)
is presented again, the entire chain descended from it is revoked
and the request returns 401 `auth.refresh_reuse_detected`. Logout
revocation is distinguished from rotation revocation so a logged-out
token presented later is a plain 401, not a chain-kill event — the
exact discriminator (e.g. ReplacedById null + RevokedUtc set =
logout) is pinned by tests. Known race: concurrent refreshes with
the same token — first wins, second looks like reuse and kills the
chain. Specified behaviour; T8 client must single-flight refreshes.
Noted in proposal threats; no grace window in T2 unless the user
asks for one.

Refresh scope: the chain must remember which organization the pair
was minted for, but RefreshToken has no OrganizationId column (T1
schema). Options: re-derive active org at refresh via the §4 rule
(simple, but a user who created a second org mid-session could see
their active org change on refresh), or add a column via a small
migration in T2. **Recommendation: re-derive in T2, revisit in T4**
when switch-organization makes active-org a real user choice that
must persist across refresh — T4 can add the column then with a
clear reason. Flagged here so the behaviour is chosen, not stumbled
into.

## 4. Active organization at login — decision 3 RESOLVED (approved 2026-12-20)

Membership has no CreatedUtc; organizations do. Deterministic rule
recommended:

- **Zero memberships:** token carries `sub` only (no `org_id`/`role`);
  `activeOrganization: null`, `memberships: []`. Such a token can
  call `GET /me`, `POST /organizations`, `POST /auth/logout` — and
  nothing tenant-scoped (there is nothing else in T2; T3 policies
  must treat missing `org_id` as forbidden for tenant endpoints).
- **One or more:** active = membership whose organization has the
  earliest `Organization.CreatedUtc` (tie-break OrganizationId) —
  stable across logins, no schema change. Switching is T4
  (FR-1.4); until then this rule is the whole story and T8 must not
  invent its own.

## 5. ADR-009 bootstrap paths and the T2/T3 boundary

T3 owns the general machinery: `ITenantContext`, EF global query
filter, session-context connection interceptor, permission policies.
T2 must not build a competing version of it, but two T2 paths touch
Membership before any of that exists:

1. **Login / `GET /me` membership read.** After password
   verification, memberships are read on a connection with
   `SESSION_CONTEXT(N'UserId')` set (read-only) and no OrganizationId
   context — the dual FILTER predicate then returns exactly the
   user's rows. T2 implements this as one narrow, named helper in
   Infrastructure (e.g. `MembershipBootstrapQueries`) that opens its
   own connection, sets context, queries, disposes. It is the only
   place in T2 that sets session context for reads, and T3 replaces
   its internals with the interceptor without changing callers.
2. **Organization creation write.** The app generates the
   Organization GUID, then in one transaction inserts Organization
   and the Owner Membership on a connection with
   `SESSION_CONTEXT(N'OrganizationId')` set to the new GUID
   server-side — satisfying the org-only BLOCK predicate. The GUID
   comes from the server, never the request, so this is not a
   tenant-from-client hole.

What T2 explicitly does **not** do: no EF global filter (queries in
T2 touch AppUser/RefreshToken, which are not tenant-owned, plus the
two paths above); no permission policies beyond `[Authorize]` /
anonymous (role enforcement is T3/T4, FR-1.5); no audit writes
(T4, FR-1.6 — login success/failure is structured-logged without
secrets in the meantime). Pooled-connection context leakage is a T3
acceptance item; T2's helper uses dedicated connections with
read-only context to avoid pre-empting that design.

## 6. Testing strategy — decision 2 RESOLVED: SQLite in-memory (approved 2026-12-20)

No Docker/SQL Server on the dev VM. Three layers:

- **Unit tests (local):** token minting/claims/expiry, refresh
  rotation + reuse chain logic against fakes, password policy
  validation, active-org selection rule, rate-limit policy config.
- **API tests via WebApplicationFactory (local):** full HTTP
  scenarios from `specs/identity/spec.md` against a substitute EF
  provider. Options: SQLite in-memory (relational: unique indexes,
  FKs and many check constraints enforced; SQL Server-specific
  column types/predicates absent) vs EF InMemory (no relational
  enforcement at all — duplicate-email and FK behaviour would be
  faked). **Recommendation: SQLite in-memory**, with provider-
  conditional model configuration kept minimal and reviewed — if
  SQL Server-specific configuration fights the SQLite provider, the
  fallback is unit/fakes locally and everything DB-backed in CI,
  decided by evidence during implementation, not by weakening
  assertions. SQLite tests prove endpoint, token and lifecycle
  logic; they prove **nothing** about RLS, session context, or the
  ADR-009 bootstrap paths, and test names/comments must say so.
- **Integration tests (CI only):** Testcontainers SQL Server suite
  extending T1's fixture: register/login/create-org against real
  RLS (membership read under UserId context returns own rows only;
  create-org bootstrap write passes BLOCK predicate; membership
  write under user-context-only fails through the real code path),
  refresh reuse against the real schema. Written in T2, skip with
  reason locally, run in CI. Until CI runs them, bootstrap/RLS
  behaviour is UNVERIFIED and reported as such.

Reqnroll scenarios in AdPilot.Specs mirror the identity spec
scenarios (NFR-10); where they need a database they follow the same
local-substitute vs CI split.

Rate limiting: ASP.NET Core rate limiter, fixed window 5/minute
partitioned by IP+email on `POST /auth/login` only; 429 problem
details `auth.rate_limited`. Tested locally via WebApplicationFactory
with a test clock/config override so the suite stays fast.

## 7. Packages and configuration (implementation notes)

New pinned packages expected (central versions, .NET 10 era):
Microsoft.AspNetCore.Authentication.JwtBearer,
Microsoft.Extensions.Identity.Core (framework hasher approved),
FluentValidation (+ DI extensions), Microsoft.EntityFrameworkCore
.Sqlite (tests only, decision 2 approved),
Microsoft.AspNetCore.Mvc.Testing (tests). Each addition justified in
the implementation commit; Domain gains no packages.

Configuration keys: `Auth:Issuer`, `Auth:Audience`,
`Auth:SigningKey` (secret), `Auth:AccessTokenMinutes` (15),
`Auth:RefreshTokenDays` (7). `.env.example`/README document them
without real values.
