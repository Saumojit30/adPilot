# T8 design — Vue shell

Requirement sources: backlog T8 (FR-1.4, depends T4, "Login and
switching work against the real API"), PRD FR-1.1/1.2/1.4/1.5,
US-1, architecture §2/§3 + A5 (Node 22), api-contract identity
catalogue + conventions, T2 identity (15-min access, 7-day
rotating refresh, reuse revokes chain, login rate limit
5/min/IP+email), T4 design (switch, permission matrix), T7
(`analytics.read`).

## 1. Environment probe (2026-12-20, this VM)

- Node **v24.22.1**, npm **10.9.4**; `npm ping` PONG (401 ms),
  registry reachable, `npm view vue version` → 3.5.48.
- **No pnpm, no yarn** on PATH. npm + committed
  `package-lock.json` is the only reproducible path here and
  in CI; do not introduce a second package manager.
- Architecture A5 pins Node 22 LTS: `engines: >=22`, CI uses
  Node 22, local Node 24 must not leak Node-24-only APIs into
  code or lockfile. Nothing was installed for this proposal.
- No Docker/browser automation verified on this VM; Playwright
  browsers would download from the registry/CDN — feasible in
  CI, unverified locally (decision 4).

## 2. Stack (pinned by docs, choices within it)

`web/` at repo root (architecture §2): Vue 3, TypeScript
(strict), Vite, Pinia, Vue Router. Settled by docs — not open
decisions. Within that:

- **HTTP**: native `fetch` wrapper, no axios. The client needs
  exactly: base URL, bearer injection, correlation id,
  problem-details parsing, single-flight refresh (§4). A
  ~150-line wrapper is fully testable; axios interceptors add
  a dependency to do the same. (Decision 3 covers types.)
- **CSS/UI** (decision 2): custom CSS with design tokens
  (CSS variables), no component library, no Tailwind. Modern
  SaaS look via tokens: neutral surface scale, one accent,
  8px spacing grid, radius/shadow scale, light + dark themes
  from the same variables (`prefers-color-scheme` default +
  manual toggle persisted as a UI preference — not a token).
- **Charts**: none in T8. T9 chooses (ECharts is the likely
  candidate) with real data shapes in hand; importing a chart
  lib into the shell now is dead weight in every bundle.
- **Lint/format**: ESLint (vue + ts) + Prettier, `vue-tsc`
  typecheck as a CI gate. Versions pinned in lockfile;
  `npm ci` everywhere, never `npm install` in CI.

## 3. Routes and guards

| Route | Guard | Content |
|---|---|---|
| `/login`, `/register` | guest-only | Auth forms (FR-1.1) |
| `/create-organization` | auth, no-org or any | FR-1.2; becomes Owner |
| `/` | auth + org | Shell home: org summary + placeholders |
| `/dashboard`, `/alerts`, `/reports` | auth + org | Placeholder pages (T9/T11/T14) |
| `/:pathMatch(.*)*` | — | Not-found page inside/outside shell |

Guard logic is a pure function of session state
(anonymous / authenticated-no-org / authenticated-with-org),
unit-tested without mounting the router. Bootstrap on first
navigation: if a stored refresh token exists (decision 1),
attempt one refresh + `GET /me` before resolving the guard,
so a reload does not flash the login page. Authenticated
no-org users are funnelled to create-organization (they can
still log out); tenant pages are unreachable without an org,
mirroring the API's 403 `tenant.forbidden` (T3 decision 5)
instead of discovering it per-request.

## 4. Session and refresh (the load-bearing part)

Server facts (T2/T4): access token 15 min; refresh token
7 days, **rotated on every use, reuse revokes the whole
chain**; switch and create-org also return a fresh pair.

- **Single-flight refresh**: one in-flight refresh promise;
  concurrent 401s queue behind it and retry **once** with the
  new access token. Without this, two parallel requests at
  minute 15 both refresh, the second presents an
  already-rotated token, and the server correctly treats it
  as reuse and revokes the chain — random logouts by design.
- Refresh is attempted proactively at ~80% of
  `expiresInSeconds` and reactively on 401
  `auth.unauthorized`; the refresh/login/register calls
  themselves never enter the retry queue.
- Refresh failure (401/403) = session over: clear tokens and
  Pinia state, redirect to `/login` with a "session expired"
  notice. No retry loop against a revoked chain.
- **Logout**: `POST /auth/logout` with the refresh token,
  then clear local state regardless of the response (server
  revocation is idempotent, T2).
- **Token storage** is decision 1 (§11). Whatever wins:
  access token is memory-only in the Pinia auth store, never
  persisted, never logged, never in a URL.

## 5. Org switching and role-aware UI (FR-1.4, US-1)

- Switcher in the shell header lists `memberships` from
  `/me`/auth responses with role labels; selecting one calls
  `POST /auth/switch-organization {organizationId,
  refreshToken}` — the single allow-listed tenant-naming
  request (api-contract). On success: replace token pair,
  re-fetch `/me`, **purge all org-scoped Pinia state**, and
  remount the current route so no previous-org data can
  render under the new org (US-1: "only Org B data").
- Switch failure 403 (membership removed since login): keep
  current session, surface problem detail, refresh `/me` so
  the stale membership disappears from the switcher.
- **Permission-driven nav**: nav items and actions render by
  permission (`analytics.read` → Dashboard, `audit.read` →
  Audit placeholder, `invitations.manage` → Members
  placeholder…), sourced per decision 6. Viewer sees no
  connect/invite affordances (US-1) — and the API still
  rejects them if called (FR-1.5). Hiding is labelled UX in
  code comments and this design; no security claim is made.
- Role is display-only in the UI (badge in switcher); no
  client code branches on role names for authorization.

## 6. API client and types

- `web/src/api/client.ts`: fetch wrapper — base `/api/v1`
  (same-origin, §7), `Authorization: Bearer`, generated
  `X-Correlation-Id` per request (architecture §3: browser
  sends it, API echoes it), JSON in/out, throws typed
  `ApiProblem {status, code, title, detail, errors?,
  correlationId}` parsed from `application/problem+json`.
- **Types** (decision 3): hand-written interfaces mirroring
  Application DTOs (`AuthResponse`, `MeResponse`,
  `MembershipDto`, …) for the shell surface. The Api exposes
  OpenAPI only in Development (`MapOpenApi`), so codegen
  needs a running Api or a committed snapshot — churn T8
  doesn't need for ~8 endpoints; revisit at T9 when the
  surface grows. Drift risk is mitigated by contract-shaped
  MSW fixtures (§9) copied from api-contract examples.
- **Money**: `type DecimalString = string & {brand}` for
  T9 readiness; formatting via string manipulation +
  `Intl.NumberFormat` on the integer part only. No
  `Number(money)` arithmetic anywhere; a lint rule bans
  `parseFloat` in `web/src`.
- **Dates**: API dates are `yyyy-MM-dd` / UTC timestamps;
  UI formats with `Intl.DateTimeFormat` in the viewer's
  locale, never shifts metric dates by timezone (T6/T7 rule).

## 7. Same-origin serving, dev proxy, CORS

Verified: the Api registers **no CORS policy** (grep of
`src/AdPilot.Api`). Options were adding CORS vs same-origin;
same-origin wins everywhere (decision 5):

- **Dev**: Vite `server.proxy: {'/api': 'http://localhost:5000'}`
  (Api compose/host port 5000). Browser origin is the Vite
  origin; no CORS preflight ever happens.
- **Prod/compose**: `web` service (multi-stage Dockerfile:
  `node:22` build → `nginx:alpine` serving `dist/`), nginx
  reverse-proxies `/api/` to `api:8080`, SPA fallback to
  `index.html`, security headers (CSP `default-src 'self'`,
  `X-Content-Type-Options`, frame denial), immutable caching
  for hashed assets, no-cache for `index.html`. Host port
  8080 (5000/5100/1433/6379 already taken). Compose-smoke CI
  gains a web health + login-page assertion.
- API base URL is therefore always relative `/api/v1`; no
  per-environment build-time config, no baked-in hostnames.
  If a future deployment splits origins, that change adds a
  narrow CORS policy then — recorded, not pre-built.

## 8. Shell UX, states, accessibility

- Layout: left sidebar (logo, nav, org switcher at top,
  user menu + logout at bottom), content column with page
  title slot. Collapses to top bar + disclosure nav under
  ~860px. Placeholder pages state which task delivers them —
  no fake data, no dead buttons pretending to work.
- Shared components: `AppShell`, `OrgSwitcher`, `NavItem`,
  `PageHeader`, `LoadingSkeleton`, `ErrorState` (problem
  title/detail + correlation id + retry), `EmptyState`,
  `FormField` (label, hint, field error from problem
  `errors`), `SubmitButton` (pending state, double-submit
  guard). Every async view has loading/error/empty states —
  the pattern T9/T11 inherit.
- Forms: client validation mirrors server rules (password
  policy from T2: ≥10 chars, upper/lower/digit) but server
  `validation.failed` field errors are authoritative and
  rendered per-field. Login failure shows the generic
  `auth.invalid_credentials` message verbatim — never hints
  which field was wrong. 429 shows a wait message and
  disables submit briefly; no client-side credential
  throttling claims.
- A11y basics: semantic landmarks, labelled controls,
  visible focus rings, `aria-current` on nav, switcher as a
  real `<select>`-equivalent listbox with keyboard support,
  contrast-checked token pairs in both themes, errors
  announced via `role="alert"`.

## 9. Testing and CI

- **Vitest + Vue Test Utils + MSW**: auth store transitions,
  single-flight refresh (parallel 401s → one refresh call,
  all retried once), refresh-failure logout, guard matrix,
  switcher purge, problem parsing, 429 rendering, permission
  nav matrix. MSW handlers return api-contract-shaped
  fixtures; no real Api needed locally.
- **CI `web` job**: `actions/setup-node` Node 22, `npm ci`
  (cache keyed on lockfile), `vue-tsc --noEmit`, ESLint,
  Vitest run, `vite build`. Runs parallel to existing jobs;
  compose-smoke additionally builds the web image and curls
  `/` + a proxied `/api/v1/health/live`.
- **Playwright e2e** (decision 4): login → switch org →
  placeholder renders, against the compose stack with seeded
  demo users (T5 seed). Real-browser proof of the backlog's
  "against the real API" done-criterion; cost is browser
  download + flake surface in CI.
- Local honesty: Vitest/MSW prove client logic only. Real
  API behaviour is proven by Playwright-in-CI (if adopted)
  and compose-smoke; until then "login works against the
  real API" stays UNVERIFIED, exactly like RLS was.

## 10. Scope boundaries

In: shell, auth pages, session/refresh, guards, switcher,
create-org, placeholders, API client, web CI job, compose
web service. Out: T9 dashboard/charts, T11 alerts, T14
reports, invitation/member/audit management UI + accept
page (recorded gap — T4 accept link has no landing page
yet), password reset (not in docs), org settings UI,
chart library, PWA/offline, i18n. Backend changes: none,
except decision 6 option (a).

## 11. Decisions — RESOLVED 2026-12-20 (all recommendations approved)

1. Token storage: (a) access memory + refresh sessionStorage.
2. UI/CSS: (a) custom CSS design tokens, no library.
3. API types: (a) hand-written for shell surface.
4. E2E: (a) Playwright smoke in CI vs compose + seeded users.
5. Prod serving: (a) nginx container same-origin.
6. Permission source: (a) additive `permissions[]` on
   AuthResponse/CreateOrganizationResponse/MeResponse.

Original options preserved below for the record.

### Options as proposed

1. **Token storage.** (a) Access in memory + refresh in
   `sessionStorage` *(recommended)*: survives reload within
   the tab, dies with it; XSS can still read it — stated
   plainly — but rotation + reuse-revocation bounds a stolen
   token's life, and CSP (§7) shrinks the XSS surface.
   (b) Both memory-only: safest, reload = re-login, hostile
   demo UX. (c) Refresh in `localStorage`: persists 7 days
   across restarts, worst XSS exposure. (d) httpOnly cookie:
   proper long-term answer, but needs backend cookie auth +
   CSRF defence + contract change — a task of its own.
2. **UI/CSS approach.** (a) Custom CSS design tokens, no
   library *(recommended)*: full control of the modern look,
   zero dependency churn, interview-explainable. (b) Tailwind:
   fast, but utility soup in templates + build config.
   (c) Component library (PrimeVue/Vuetify): fastest forms/
   tables, heavy bundle, generic look, version lock-in.
3. **API types.** (a) Hand-written for shell surface
   *(recommended)*, revisit codegen at T9. (b) OpenAPI
   codegen now: needs running Api or committed snapshot,
   generated-code review noise for ~8 endpoints.
4. **E2E in CI.** (a) Playwright smoke in CI now
   *(recommended)*: proves the backlog done-criterion
   against the real stack. (b) Defer to T9: shell ships on
   MSW evidence only, "real API" claim stays unverified.
5. **Production serving.** (a) nginx container + reverse
   proxy, same-origin *(recommended)*. (b) Api serves static
   files: one container fewer, couples web deploys to Api
   and pollutes the .NET project with `wwwroot`. (c) Separate
   origin + CORS policy: new attack surface for no benefit.
6. **Permission source for nav.** `/me` returns role, not
   permissions. (a) Additive `permissions: string[]` on
   `MeResponse`/`AuthResponse` from the server map
   *(recommended)*: one source of truth, tiny backend change,
   matrix test already exists server-side. (b) Mirror the
   role→permission map in TypeScript: zero backend change,
   silent drift risk every future task.

## 12. Implementation verification (2026-12-20, local)

- Web: `npm ci` lockfile committed; Vitest **16/16** (guard matrix,
  single-flight refresh parallel-401, refresh-failure logout, switch
  purge/epoch, token console-absence, login field errors/429/generic
  credentials, money formatting, permission nav); ESLint clean with
  `parseFloat` ban proven capable of failing (temporary probe file);
  `vue-tsc --noEmit` clean; `vite build` clean (114 kB main chunk).
- Backend (decision 6 only): build 0 warnings/errors, UnitTests
  **304/304** (permissions assertions added to existing identity API
  tests), Specs **23/23**, Integration **1 passed + 44 skipped**
  (DockerUnavailable, unchanged).
- Dev-server smoke: Vite serves shell + `/login` 200 locally;
  proxied `/api` returns 500 here because no Api is running on this
  VM — labelled honestly, not a real-API claim.
- UNVERIFIED until CI: compose web image + nginx proxy/CSP/SPA
  fallback, Playwright login/switch against the seeded real stack,
  web CI job on Node 22. MSW evidence proves client logic only.
