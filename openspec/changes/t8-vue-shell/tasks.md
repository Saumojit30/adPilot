# T8 tasks — Vue shell

Planning only until decisions in design.md §11 are approved.
Checkboxes tick during implementation; CI-only items ticked as
*written*, verified when the CI run covering them is green.

## 1. Scaffold

- [ ] 1.1 `web/` Vite + Vue 3 + TypeScript strict + Pinia +
  Vue Router; npm lockfile committed; `engines >=22`;
  ESLint + Prettier + `vue-tsc` scripts; `.gitignore`
  node_modules/dist
- [ ] 1.2 Design tokens + light/dark themes; base components
  (AppShell, PageHeader, LoadingSkeleton, ErrorState,
  EmptyState, FormField, SubmitButton)
- [ ] 1.3 Vite dev proxy `/api` → `http://localhost:5000`;
  relative `/api/v1` base everywhere, no env-baked hosts

## 2. API client and types

- [ ] 2.1 Fetch wrapper: bearer injection, correlation id,
  problem-details parsing into typed `ApiProblem`
- [ ] 2.2 Hand-written DTO types for auth/me/org surface
  (decision 3); `DecimalString` branded type; `parseFloat`
  lint ban in `web/src`
- [ ] 2.3 MSW handlers + fixtures shaped from api-contract
  examples (login, me, switch, problem, 429)

## 3. Session

- [ ] 3.1 Auth Pinia store: login/register/logout/create-org,
  token storage per decision 1, access token memory-only
- [ ] 3.2 Single-flight refresh + queued 401 retry-once;
  proactive refresh at ~80% of expiry; refresh failure =
  clear + redirect with session-expired notice
- [ ] 3.3 Bootstrap: stored refresh → refresh + `/me` before
  first guard resolution, no login-page flash
- [ ] 3.4 Tests: parallel 401s → exactly one refresh call;
  reuse/failure path logs out; logout clears even on API
  failure; tokens absent from console/logs (spy assertion)

## 4. Routes, guards, pages

- [ ] 4.1 Router + guard matrix (guest-only / auth /
  auth+org / no-org funnel), pure guard function unit tests
- [ ] 4.2 Login + register pages: field errors from problem
  `errors`, generic invalid-credentials message, 429 UX,
  double-submit guard
- [ ] 4.3 Create-organization page (no-org state and from
  switcher); becomes Owner, token pair replaced
- [ ] 4.4 Placeholder pages Dashboard/Alerts/Reports naming
  their delivering task; not-found page

## 5. Org switcher and permission nav

- [ ] 5.1 OrgSwitcher: memberships + role labels, switch
  call, token replacement, org-state purge + route remount,
  403 stale-membership handling with `/me` refresh
- [ ] 5.2 Permission-driven nav per decision 6; Viewer sees
  no Admin affordances (US-1); role badge display-only;
  comment + test asserting hiding is UX, API enforces
- [ ] 5.3 If decision 6(a): additive `permissions` on
  `MeResponse`/`AuthResponse` + server matrix assertion;
  if 6(b): TS mirror map + drift-warning comment + test
- [ ] 5.4 Responsive shell (sidebar → top bar), a11y pass:
  landmarks, focus rings, aria-current, keyboard switcher,
  role=alert errors, contrast in both themes

## 6. Serving and CI

- [ ] 6.1 `deploy/web.Dockerfile` (node:22 build → nginx),
  nginx config: SPA fallback, `/api/` proxy to `api:8080`,
  security headers/CSP, asset caching; compose `web`
  service on host port 8080 (decision 5)
- [ ] 6.2 CI `web` job: Node 22, `npm ci`, typecheck, lint,
  Vitest, build; compose-smoke curls web `/` and proxied
  `/api/v1/health/live`
- [ ] 6.3 Playwright smoke per decision 4 (login → switch →
  placeholder against compose + seeded users), or recorded
  deferral with UNVERIFIED label kept

## 7. Docs and close-out

- [ ] 7.1 README: web quickstart (dev proxy, compose port),
  roadmap/status updated; architecture web row no longer
  "planned" for the shell
- [ ] 7.2 Record decisions RESOLVED in proposal/design;
  verification section with exact test counts, honest
  local-vs-CI split
- [ ] 7.3 Archive change after CI green + user review
  (with T4–T7 batch if still pending)
