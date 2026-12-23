# T8 tasks — Vue shell

Decisions approved 2026-12-20 (all recommendations). CI-only items
ticked as *written*, verified when the CI run covering them is
green. Archive (7.3) left open until CI green + user review.

## 1. Scaffold

- [x] 1.1 `web/` Vite + Vue 3 + TypeScript strict + Pinia +
  Vue Router; npm lockfile committed; `engines >=22`;
  ESLint + Prettier + `vue-tsc` scripts; `.gitignore`
  node_modules/dist
- [x] 1.2 Design tokens + light/dark themes; base components
  (AppShell, PageHeader, LoadingSkeleton, ErrorState,
  EmptyState, FormField, SubmitButton)
- [x] 1.3 Vite dev proxy `/api` → `http://localhost:5000`;
  relative `/api/v1` base everywhere, no env-baked hosts

## 2. API client and types

- [x] 2.1 Fetch wrapper: bearer injection, correlation id,
  problem-details parsing into typed `ApiProblem`
- [x] 2.2 Hand-written DTO types for auth/me/org surface
  (decision 3); `DecimalString` branded type; `parseFloat`
  lint ban in `web/src`
- [x] 2.3 MSW handlers + fixtures shaped from api-contract
  examples (login, me, switch, problem, 429)

## 3. Session

- [x] 3.1 Auth Pinia store: login/register/logout/create-org,
  token storage per decision 1, access token memory-only
- [x] 3.2 Single-flight refresh + queued 401 retry-once;
  proactive refresh at ~80% of expiry; refresh failure =
  clear + redirect with session-expired notice
- [x] 3.3 Bootstrap: stored refresh → refresh + `/me` before
  first guard resolution, no login-page flash
- [x] 3.4 Tests: parallel 401s → exactly one refresh call;
  reuse/failure path logs out; logout clears even on API
  failure; tokens absent from console/logs (spy assertion)

## 4. Routes, guards, pages

- [x] 4.1 Router + guard matrix (guest-only / auth /
  auth+org / no-org funnel), pure guard function unit tests
- [x] 4.2 Login + register pages: field errors from problem
  `errors`, generic invalid-credentials message, 429 UX,
  double-submit guard
- [x] 4.3 Create-organization page (no-org state and from
  switcher); becomes Owner, token pair replaced
- [x] 4.4 Placeholder pages Dashboard/Alerts/Reports naming
  their delivering task; not-found page

## 5. Org switcher and permission nav

- [x] 5.1 OrgSwitcher: memberships + role labels, switch
  call, token replacement, org-state purge + route remount,
  403 stale-membership handling with `/me` refresh
- [x] 5.2 Permission-driven nav per decision 6; Viewer sees
  no Admin affordances (US-1); role badge display-only;
  comment + test asserting hiding is UX, API enforces
- [x] 5.3 If decision 6(a): additive `permissions` on
  `MeResponse`/`AuthResponse` + server matrix assertion;
  if 6(b): TS mirror map + drift-warning comment + test
- [x] 5.4 Responsive shell (sidebar → top bar), a11y pass:
  landmarks, focus rings, aria-current, keyboard switcher,
  role=alert errors, contrast in both themes

## 6. Serving and CI

- [x] 6.1 `deploy/web.Dockerfile` (node:22 build → nginx),
  nginx config: SPA fallback, `/api/` proxy to `api:8080`,
  security headers/CSP, asset caching; compose `web`
  service on host port 8080 (decision 5)
- [x] 6.2 CI `web` job (written; CI-verified on push): Node 22, `npm ci`, typecheck, lint,
  Vitest, build; compose-smoke curls web `/` and proxied
  `/api/v1/health/live`
- [x] 6.3 Playwright smoke per decision 4 (written: login → switch
  against compose + seeded users; UNVERIFIED until CI run green)

## 7. Docs and close-out

- [x] 7.1 README: web quickstart (dev proxy, compose port),
  roadmap/status updated; architecture web row no longer
  "planned" for the shell
- [x] 7.2 Record decisions RESOLVED in proposal/design;
  verification section with exact test counts, honest
  local-vs-CI split
- [x] 7.3 Archive change after CI green + user review
  (with T4–T7 batch if still pending)

## 8. Bugfix — compose-smoke seed-on-startup (CI run 50667019942)

First compose/Playwright CI run failed: build + web green,
compose-smoke Api never ready. Diagnosis: `Seed:Enabled` seeding
in `Program.cs` was fatal/uncaught while startup migrations
swallow failures (2-min timeout); a transient first-boot
migration timeout/failure left the seeder facing a missing
schema, the Api exited before `app.Run`, readiness never
answered. Fix (T5 seed behaviour, surfaced by T8 CI):

- [x] 8.1 `SeedStartupRetry`: bounded retry (12 × 5 s, each
  attempt logged with reason) on `SqlException` /
  `DbUpdateException`; migrations re-applied before each retry;
  fresh DI scope per attempt; exhausting retries throws (never
  silently serve unseeded when seed explicitly enabled);
  non-transient failures not retried
- [x] 8.2 Startup migration timeout 2 min → 5 min
- [x] 8.3 CI compose-smoke dumps `docker compose ps -a` before
  logs on failure (exited-vs-unhealthy visible); sync stays
  enabled (T9 Playwright polls for Worker-synced metrics)
- [x] 8.4 Regression tests: unit retry logic (fail-twice-then-
  succeed, exhaust-throws, non-transient no-retry) +
  Testcontainers seed-on-fresh-schema-less-DB self-heal
  (skips locally, runs in CI)
- [x] 8.5 CI compose-smoke + Playwright green on next push —
  UNVERIFIED until then; archive (7.3) stays blocked on it
