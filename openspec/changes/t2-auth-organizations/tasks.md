# T2 tasks — authentication and organizations

Proposal only until approved with the open decisions in proposal.md
(hasher, local test DB, active-org rule, signing). Tests first where
practical; each step independently verifiable. No step claims SQL
Server/RLS verification locally — that is CI-only (design.md §6).

## 1. Test scaffolding first

- [ ] 1.1 Add pinned packages (JwtBearer, Identity.Core if framework
      hasher approved, FluentValidation, Mvc.Testing, EF Sqlite for
      tests if approved) to `Directory.Packages.props`; build clean.
- [ ] 1.2 WebApplicationFactory test host with substitute DB +
      test signing key/lifetimes via configuration; prove it boots
      and `/health/live` still answers. Name the substitute honestly
      in code (it does not prove RLS).
- [ ] 1.3 Reqnroll feature for identity scenarios
      (`specs/identity/spec.md`) wired to the test host; scenarios
      fail for the right reason (404/501) before implementation.

## 2. Application layer (no HTTP, no EF)

- [ ] 2.1 DTOs + FluentValidation validators: register, login,
      refresh, create-organization; password policy pinned by unit
      tests (weak password rejected with field error).
- [ ] 2.2 Interfaces: `IPasswordHasher`, `ITokenService` (mint
      access token with sub/org_id/role, generate+hash refresh
      token), user/membership/refresh-token store abstractions.
- [ ] 2.3 Use cases: register, login (incl. dummy-hash timing path
      and active-org selection rule), refresh with rotation + reuse
      chain revocation, logout, create organization, get-me.
      Unit tests for rotation/reuse/active-org logic against fakes.

## 3. Infrastructure implementations

- [ ] 3.1 Password hasher implementation per approved decision;
      hash/verify + rehash-needed behaviour unit-tested.
- [ ] 3.2 JWT token service (HS256 per decision, config-driven
      issuer/audience/lifetimes, fail-fast on missing/short key
      outside Development).
- [ ] 3.3 EF-backed stores for AppUser/RefreshToken; refresh
      rotation in one transaction (ReplacedById chain).
- [ ] 3.4 ADR-009 bootstrap helper: membership read under UserId
      session context; organization+Owner-membership creation under
      server-set OrganizationId context (app-generated GUID), one
      transaction. Narrow and named; T3 replaces internals later.

## 4. Api wiring

- [ ] 4.1 JwtBearer authentication + authorization; anonymous only
      on register/login/refresh/health. Expired/invalid token → 401
      problem details.
- [ ] 4.2 Controllers for the six endpoints, mapping to use cases;
      problem-details codes `auth.invalid_credentials`,
      `auth.email_taken`, `auth.refresh_reuse_detected`,
      `auth.rate_limited`, `validation.failed`. No tenant/user/role
      accepted from request fields; no passwords/tokens in logs.
- [ ] 4.3 Login rate limiting: 5/minute per IP+email → 429.
- [ ] 4.4 Configuration documented: `Auth:*` keys in README and
      `.env.example` (no real secrets); dev key via user-secrets.

## 5. Verification

- [ ] 5.1 Local: build 0 warnings/errors; unit + Reqnroll + API
      tests green with exact counts (register/login, wrong password
      generic 401, rotation, reuse revokes chain, weak password
      400, create-org Owner + org_id claim, expired token 401,
      rate limit 429, no-org token behaviour).
- [ ] 5.2 Integration tests written for CI: real-RLS bootstrap
      paths (UserId-context membership read, org-context create-org
      write, user-context-only membership write rejected through
      real code), refresh lifecycle on real schema. Skip-with-reason
      locally; do not claim they pass.
- [ ] 5.3 Manual smoke: run Api locally, register → login → /me →
      create organization → /me shows Owner membership; correlation
      ID present; logs contain no password/token. Stop server,
      ports free.
- [ ] 5.4 `openspec validate --all` passes; README status + docs
      updated if behaviour deviated; archive change and fold
      identity delta into `openspec/specs/identity/` only when
      acceptance criteria are met, with CI-only items explicitly
      listed as unverified in the completion report.
