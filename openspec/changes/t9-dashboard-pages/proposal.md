# T9 — Vue dashboard pages

Status: IMPLEMENTED 2026-12-21 (feat commit `39634ec`), not
archived — archive after CI green + user review. All six decisions
approved as recommended (ECharts modular lazy chunk; presets
7/30/60 + custom default 30 ending yesterday UTC; URL query range
state; spend-neutral KPI colour; minimal ad-accounts page in T9; no
client cache beyond in-flight dedupe). No backend change was needed. Backlog task T9 in
`docs/task-backlog.md` (depends on T7, T8; FR-4.1 to 4.4;
done when "US-4 and US-5 scenarios pass"). T0–T3
done/archived/CI-verified; T4+T5 CI-verified (run
50648709822), T6 CI-verified (50658275939), T7 CI-verified
(50660377935), T8 implemented locally (`d58fbba`, `f6c0763`),
all unarchived pending user review. Archiving T4–T8 is out
of scope here. One change per task (user instruction
2026-12-20).

## Why

The backend can answer every dashboard question (T7) and the
shell can log in and switch orgs (T8), but the Dashboard nav
item still renders a placeholder. T9 is the first screen a
user actually judges the product by: KPI cards with
previous-period change, a daily trend splittable by channel,
a channel comparison, a sortable/filterable campaign table,
and drill-down to daily metrics (FR-4.1–4.4, US-4, US-5).
It is also where the decimal-string money discipline meets
its hardest test — charts need numbers, and the conversion
point must be single, sanctioned and unable to leak float
math into displayed figures.

## What changes

Per `docs/task-backlog.md` T9, `docs/prd.md` FR-4.1–4.4,
US-4/US-5, `docs/api-contract.md` analytics catalogue +
T7 semantics, T7 design (five endpoints, metric definitions,
decimal-string JSON, null ratios, zero-fill + `hasData`,
freshness `isStale`/`lastSyncUtc`), T8 design (shell,
`DecimalString`, `parseFloat` ban, permission nav, org
epoch purge, placeholders):

- **Overview page** (`/dashboard`): KPI cards (spend,
  conversions, ROAS, CPA) with previous-period change,
  trend chart (metric selector, split-by-channel toggle),
  channel breakdown table, stale-data banner (US-4).
- **Campaigns page** (`/campaigns`): server-paginated,
  sortable, channel/status/search-filtered table; row click
  drills down (US-5).
- **Campaign detail** (`/campaigns/:id`): daily chart +
  daily table for the selected range, identical-404
  handling for cross-tenant/unknown ids.
- **Date range**: presets + custom, URL query state
  (decision 3), shared across the three pages.
- **Chart library** per decision 1, lazy-loaded with the
  dashboard routes; single sanctioned decimal-string →
  chart-number conversion; exact values always rendered
  from the original strings.
- **Ad accounts page** per decision 5 (T8 placeholder is
  labelled T9; backlog T9 is FR-4.1–4.4 only — boundary
  stated explicitly in design §2).
- **Tests**: Vitest/MSW golden rendering from fixture
  payloads, formatting unit tests, Playwright CI smoke
  extension (seeded login → KPIs → drill-down), labelled
  CI-only until that run is green.

New capability `dashboard` rather than extending
`web-shell`: web-shell is the session/client contract
(auth, guards, switching); dashboard is the analytics
presentation contract (metric display semantics, range
state, chart conversion) that T11/T14 screens will cite
without inheriting session rules. Baseline specs are
untouched; no backend change is expected — T7's endpoints
are consumed as-is. If implementation finds a backend gap,
it stops and reports instead of silently widening scope.

## Scope out

Alerts UI (T11), reports UI (T14), CSV export (FR-4.5,
priority C, deferred in T7 as a recorded decision),
members/audit management UI, invitation accept landing
page (recorded T8 gap), real-time updates/polling,
week/month granularity (T7 API is daily), archiving T4–T8.

## Forbidden shortcuts

- No float money display math; no client-side ratio
  recomputation from rounded display values — ratios render
  from API values only.
- No `parseFloat` anywhere; chart-number conversion only
  through the single sanctioned function (design §4).
- No tenant identifier from client state in any request
  (T3/T8 rule; switch DTO remains the only exception).
- No authz-by-hiding claims: nav/affordance hiding is UX,
  `analytics.read` and friends enforce server-side.
- No fake data, no client-side aggregation of raw rows to
  "fix" totals — channel split sums to total because the
  API guarantees it (US-4), and the UI asserts nothing it
  cannot source.
