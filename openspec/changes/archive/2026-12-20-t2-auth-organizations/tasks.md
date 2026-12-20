# T2 tasks — authentication and organizations

Approved 2026-12-20 with all four recommendations (framework PBKDF2,
SQLite in-memory local tests, earliest-org/none active-org rule,
HS256). Tests first where
practical; each step independently verifiable. No step claims SQL
Server/RLS verification locally — that is CI-only (design.md §6).

## 1. Test scaffolding first

- [x] 1.1 Add pinned packages (JwtBearer, Identity.Core if framework
      hasher approved, FluentValidation, Mvc.Testing, EF Sqlite for
      tests if approved) to `Directory.Packages.props`; build clean.
- [x] 1.2 WebApplicationFactory test host with substitute DB +
      test signing key/lifetimes via configuration; prove it boots
      and `/health/live` still answers. Name the substitute honestly
      in code (it does not prove RLS).
- [x] 1.3 Reqnroll feature for identity scenarios
      (`specs/identity/spec.md`) wired to the test host; scenarios
      fail for the right reason (404/501) before implementation.

## 2. Application layer (no HTTP, no EF)

- [x] 2.1 DTOs + FluentValidation validators: register, login,
      refresh, create-organization; password policy pinned by unit
      tests (weak password rejected with field error).
- [x] 2.2 Interfaces: `IPasswordHasher`, `ITokenService` (mint
      access token with sub/org_id/role, generate+hash refresh
      token), user/membership/refresh-token store abstractions.
- [x] 2.3 Use cases: register, login (incl. dummy-hash timing path
      and active-org selection rule), refresh with rotation + reuse
      chain revocation, logout, create organization, get-me.
      Unit tests for rotation/reuse/active-org logic against fakes.

## 3. Infrastructure implementations

- [x] 3.1 Password hasher implementation per approved decision;
      hash/verify + rehash-needed behaviour unit-tested.
- [x] 3.2 JWT token service (HS256 per decision, config-driven
      issuer/audience/lifetimes, fail-fast on missing/short key
      outside Development).
- [x] 3.3 EF-backed stores for AppUser/RefreshToken; refresh
      rotation in one transaction (ReplacedById chain).
- [x] 3.4 ADR-009 bootstrap helper: membership read under UserId
      session context; organization+Owner-membership creation under
      server-set OrganizationId context (app-generated GUID), one
      transaction. Narrow and named; T3 replaces internals later.

## 4. Api wiring

- [x] 4.1 JwtBearer authentication + authorization; anonymous only
      on register/login/refresh/health. Expired/invalid token → 401
      problem details.
- [x] 4.2 Controllers for the six endpoints, mapping to use cases;
      problem-details codes `auth.invalid_credentials`,
      `auth.email_taken`, `auth.refresh_reuse_detected`,
      `auth.rate_limited`, `validation.failed`. No tenant/user/role
      accepted from request fields; no passwords/tokens in logs.
- [x] 4.3 Login rate limiting: 5/minute per IP+email → 429.
- [x] 4.4 Configuration documented: `Auth:*` keys in README and
      `.env.example` (no real secrets); dev key via user-secrets.

## 5. Verification

- [x] 5.1 Local: build 0 warnings/errors; unit + Reqnroll + API
      tests green with exact counts (register/login, wrong password
      generic 401, rotation, reuse revokes chain, weak password
      400, create-org Owner + org_id claim, expired token 401,
      rate limit 429, no-org token behaviour).
- [x] 5.2 Integration tests written for CI: real-RLS bootstrap
      paths (UserId-context membership read, org-context create-org
      write, user-context-only membership write rejected through
      real code), refresh lifecycle on real schema. Skip-with-reason
      locally; do not claim they pass.
- [x] 5.3 Manual smoke: run Api locally, register → login → /me →
      create organization → /me shows Owner membership; correlation
      ID present; logs contain no password/token. Stop server,
      ports free.
      PARTIAL 2026-12-20: full flow proven via WebApplicationFactory
      API tests (SQLite substitute) + Reqnroll; live Api smoke proved
      /health/live 200, /health/ready 503 naming sqlserver+redis,
      /me 401 problem details with correlation ID, and no password in
      logs. Register flow against a real database not run locally
      (no SQL Server here). SUPERSEDED 2026-12-20 by CI evidence:
      GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20) — both jobs success, including the Testcontainers
      integration step (real-SQL-Server bootstrap/refresh suites)
      and compose-smoke Api readiness. No manual local DB smoke
      was ever run; this tick rests on the CI run, not on one.
      Exact CI test counts are not readable (run logs need auth),
      so none are claimed.
- [x] 5.4 `openspec validate --all` passes; README status + docs
      updated if behaviour deviated; archive change and fold
      identity delta into `openspec/specs/identity/` only when
      acceptance criteria are met, with CI-only items explicitly
      listed as unverified in the completion report.
      PARTIAL 2026-12-20: validate --all passes (3/3), README/docs
      updated. COMPLETED 2026-12-20: CI verification landed
      (GitHub Actions run 50643723645 on commit 11f8e86 (2026-12-20), both jobs success); user approved archiving; change
      archived and identity delta folded into
      `openspec/specs/identity/`. No CI-only items remain
      unverified for this change; exact CI test counts not
      readable (logs need auth), none claimed.
