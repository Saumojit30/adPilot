# T8 — Vue shell: login, org switch, guards, API client

Status: IMPLEMENTED 2026-12-20, not archived. All six decisions
approved (recommendations) and recorded RESOLVED in design.md §11.
Local verification: Vitest 16/16, lint clean (parseFloat ban proven
to fail), vue-tsc + vite build clean, backend UnitTests 304/304,
Specs 23/23, Integration 1 passed + 44 skipped. Compose/nginx
serving and Playwright real-stack smoke are CI-only, UNVERIFIED
until the push covering this change is green. Backlog task T8 in
`docs/task-backlog.md` (depends on T4; FR-1.4; done when "Login
and switching work against the real API"). T0–T3
done/archived/CI-verified; T4+T5 CI-verified (run 50648709822),
T6 CI-verified (run 50658275939), T7 implemented locally
(`7431ad7`, `a485719`), all unarchived pending user review.
Archiving T4–T7 is out of scope here. One change per task (user
instruction 2026-12-20).

## Why

Seven tasks of backend have no face. The API can authenticate,
switch organizations, ingest and aggregate, but the only clients
so far are tests and curl. T8 builds the shell every later
screen hangs off — login/register, session handling with refresh
rotation, organization switching (FR-1.4, US-1), route guards,
role-aware navigation, and the typed API client T9/T11/T14 will
reuse. Getting token storage and the refresh queue wrong here
means every later page inherits a session bug; getting the
tenant rules wrong (tenant id from client state) would undo
T3/T4's barriers from the browser side. The shell is small;
its decisions are load-bearing.

## What changes

Per `docs/task-backlog.md` T8, `docs/prd.md` FR-1.1/FR-1.2/
FR-1.4/FR-1.5, US-1, `docs/architecture.md` §2 (`web/` = Vue 3
+ TypeScript + Vite + Pinia + Vue Router — stack already pinned
by docs, not re-decided here), `docs/api-contract.md` identity
catalogue + conventions (problem details, decimal-string money,
correlation id), T4 design (switch endpoint, permission matrix),
T7 design (`analytics.read` Viewer+):

- **New `web/` app**: Vue 3 + TypeScript + Vite + Pinia + Vue
  Router, npm only (environment probe in design §1: Node
  24.22.1 / npm 10.9.4 here, registry reachable, no pnpm/yarn;
  CI pins Node 22 per architecture A5). No component library;
  custom CSS design tokens (decision 2). Chart library deferred
  to T9, where the need is concrete.
- **Auth pages + session**: login, register, logout, create-
  organization (no-org state), token storage per decision 1,
  single-flight refresh with queued 401 retry, route guards
  (guest-only / requires-auth / requires-org), RFC 9457 problem
  rendering with field errors, 429 `auth.rate_limited` UX.
- **Org context**: `/me` bootstrap, org switcher calling T4's
  `POST /auth/switch-organization` (the single allow-listed
  tenant-naming request), token-pair replacement + client cache
  purge on switch, permission-driven nav (hiding is UX, never
  security — FR-1.5 stays server-side, US-1).
- **App shell**: sidebar layout with placeholder sections for
  Dashboard (T9), Alerts (T11), Reports (T14), responsive
  collapse, shared loading/error/empty state components,
  light/dark via CSS variables.
- **Same-origin API access**: the Api has **no CORS policy**
  (verified in code), so dev uses the Vite proxy and production
  an nginx reverse proxy — browser always talks same-origin,
  no CORS surface is added (decision 5).
- **Typed API client**: hand-written TypeScript types for the
  shell surface (auth/me/org) mirroring Application DTOs,
  problem-details parsing, `X-Correlation-Id` propagation,
  decimal-string money type that never becomes a float.
- **New `web-shell` capability spec**: identity and
  membership-access govern who may do what server-side;
  web-shell is the browser client contract (session handling,
  guards, org-switching UX) that T9/T11/T14 pages inherit.
- **Tests + CI**: Vitest + Vue Test Utils + MSW-mocked API for
  auth store / refresh queue / guards / switcher; new `web` CI
  job (Node 22, `npm ci`, typecheck, lint, unit tests, build);
  Playwright e2e per decision 4.

## Scope out

- Dashboard pages and charts (T9), alerts screen (T11),
  reports UI (T14) — nav placeholders only.
- Invitation/member/audit management UI and the invitation
  accept page: backlog T8 is login/switch/guards/client only.
  Recorded gap: T4's accept link has no landing page until a
  later task adds one; the API flow itself is complete.
- Password reset / email verification (not in docs), SSO/MFA,
  profile settings, org settings PATCH UI (FR-5.4, T10-era).
- Any backend change except the optional additive `permissions`
  array on `/me` if decision 6 goes that way.
- Archiving T4–T7.

## Forbidden shortcuts

- No tenant id from client state, route, query or storage in
  any request except the switch DTO (T3/T4 rule, US-1).
- No authz-by-hiding claims: hidden nav/actions are UX; every
  permission is re-enforced server-side (FR-1.5).
- No tokens in logs, URLs, analytics or error reports; no
  password persistence anywhere.
- No float money: decimal strings stay strings; formatting is
  string-based, arithmetic on money does not happen in the UI.
- No refresh-token reuse by design: concurrent refreshes are
  single-flight, because the server revokes the chain on reuse
  (T2) — a naive interceptor would log users out at random.
- No CORS wildcard to make dev work; same-origin proxy instead.
