# T9 design — Vue dashboard pages

Requirements: FR-4.1–4.4, US-4, US-5 (`docs/prd.md`);
analytics catalogue + T7 semantics (`docs/api-contract.md`);
T7 design (endpoints, definitions, freshness); T8 design
(shell, session, epoch purge, `DecimalString`). Backlog T9
depends on T7+T8, done when US-4/US-5 scenarios pass.

## 1. Pages and routes

All routes `auth-org` guarded (T8 matrix), nav gated on
`analytics.read` (Viewer+; hiding is UX, API enforces).

| Route | Page | API |
|---|---|---|
| `/dashboard` | Overview: KPI cards, trend, channels | `GET /analytics/overview`, `/trend`, `/channels` |
| `/campaigns` | Campaign table | `GET /analytics/campaigns` |
| `/campaigns/:id` | Campaign daily drill-down | `GET /analytics/campaigns/{id}/daily` |
| `/ad-accounts` | Per decision 5 | T5/T6 account + sync endpoints |

Dashboard replaces the T8 placeholder; HomeView copy updated
to point at the real dashboard. Campaigns gets its own nav
item (`analytics.read`).

## 2. Scope boundary: ad-accounts page (decision 5)

Backlog T9 is FR-4.1–4.4 only — no account-management FR.
But T8 shipped the Ad accounts placeholder labelled "T9",
and the overview empty state ("no accounts connected")
needs a CTA that goes somewhere real. Options in §10.
Recommended: minimal page — list with status/lastSync/
lastError, connect form, sync-now, disconnect — because
every endpoint already exists (T5/T6), permissions already
exist (`adaccounts.read/write/sync`), and without it a
fresh org is a dead end in the demo. It is deliberately
thin: no edit, no purge UI (purge stays API-only), no
sync-run history beyond last status. If deferred instead,
the placeholder is relabelled "a later task" and the empty
state says an Admin connects accounts via API — honest,
but a visible hole.

## 3. Date range and URL state (decisions 2, 3)

- Presets 7 / 30 / 60 days + custom from/to. Presets end
  **yesterday UTC** (matching T7's default window and
  US-4's "last 7 days" over complete days; today is a
  partial sync day and would distort changePct).
- Default: 30-day preset, and the UI sends explicit
  `from`/`to` always (never relies on API default, so the
  URL fully describes the view).
- State lives in the URL query (`from`, `to`, plus
  page-specific `metric`, `groupBy`, `channel`, `status`,
  `search`, `sort`, `page`): shareable links, back-button
  works, refresh keeps the view. Invalid query values
  fall back to defaults with the URL corrected, never a
  broken page; API 400s still render as errors (defence in
  depth, not silent client fixing of server rules).
- Range is shared: navigating overview → campaigns →
  detail carries `from`/`to`. Org switch (T8 epoch)
  purges page state and refetches under the new org;
  range params survive (they name no tenant).

## 4. Charts and the number conversion point (decision 1)

Charts need JS numbers; money is `DecimalString`. Exactly
one sanctioned conversion:

- `web/src/lib/chartNumbers.ts` exports
  `decimalToChartNumber(value: DecimalString): number`
  using `Number(value)`. It is the only place a decimal
  string becomes a number, used only for chart geometry
  (point positions, axis scale).
- Lint: `parseFloat` ban stays global; a new selector bans
  `Number(...)` on `DecimalString`-typed values everywhere
  except `chartNumbers.ts` (file-scoped override), proven
  capable of failing with a probe like T8's ban.
- Exact figures never come from the number: tooltips,
  KPI cards, tables and the chart's data-table fallback
  format the original string via `formatMoney` and friends
  (tooltip formatter looks the string up by point index).
  Axis tick labels are scale labels, formatted compactly
  from numbers — labelled as axis scale, never presented
  as exact amounts.
- `hasData=false` days render as gaps/breaks in the line
  (null point), not as zero dips — T6/T7 absence-not-zero
  semantics survive into the chart. Zero-with-data renders
  as a real zero point. This distinction is tested.

Library options in §10. Whichever wins: lazy-loaded via
route-level dynamic import so login/shell bundle does not
carry it; light/dark themes from T8 design tokens (chart
colours are token-driven, re-render on theme toggle);
resize handling; `prefers-reduced-motion` disables
animation. Accessibility: every chart ships a visually
toggleable data table with the same values (also the
screen-reader path), chart canvas `aria-label` summary.

## 5. KPI cards and formatting (decision 4)

- Cards: Spend, Conversions, ROAS, CPA (FR-4.1), each
  value + previous value + `changePct`. Currency is the
  overview response `currency` (org reporting currency) —
  never assumed, never from client state.
- Formatting from strings: money grouped, 2dp, currency
  code prefix (existing `formatMoney`); conversions
  integer-grouped; ROAS `3.42×`; CPA money. Null ratio
  (div-zero, T7) renders `—` with a title explaining
  "no conversions in range" style reason; null
  `changePct` renders `—`, never `0%` or `∞`.
- Direction semantics: arrow shows direction always;
  colour only where good/bad is unambiguous — ROAS and
  conversions up = positive, CPA up = negative, **spend
  is neutral** (spending more is neither good nor bad
  without context; colouring it green/red would mislead).
  Colour is never the only signal (arrow + signed %).
- Number compaction (1.2M) only on axis ticks and KPI
  values above a threshold, with exact value in `title`;
  tables always exact.

## 6. Trend, channels, campaigns, detail

- Trend: metric selector (spend/conversions/clicks/
  impressions — T7 whitelist), split-by-channel toggle
  (`groupBy=channel`); split series sum to total per day
  by API guarantee (US-4) — UI does not re-aggregate.
  Channel colours stable per channel across pages.
- Channels table: one row per channel (T7 zero-fills
  account channels), same totals shape as KPI block.
- Campaigns: server pagination/sort/filter only — the
  client never sorts or filters a page locally (that
  would lie about the full set). Sort whitelist headers
  with `aria-sort`; null ratios last is API behaviour,
  rendered `—`. Search debounced 300 ms, resets to
  page 1. Filter chips for channel/status. Row click →
  detail, carrying range; back returns to the same
  table state via URL.
- Detail: daily chart (spend + conversions, dual series)
  + daily table (zero-filled, `hasData` shown as "no
  data" row styling); 404 renders the shared not-found
  state with no hint whether the id exists in another
  tenant (identical-404 preserved end to end).

## 7. Freshness, empty, loading, error states

- `isStale` (>36h, US-4/NFR-7) → stale banner on
  overview naming `lastSyncUtc` relative time; banner
  also when `lastSyncUtc` is null but accounts exist
  ("never synced"). Freshness fields come from the
  overview response (outside Redis cache, T7).
- Empty states distinguished: no accounts connected →
  CTA to ad-accounts (decision 5); accounts but no data
  in range → "no data for this range" with range hint;
  campaigns filter matching nothing → clear-filters
  action. Never a blank chart pretending to be zero.
- Loading: skeletons per card/chart/table, previous data
  kept visible with a subtle updating indicator on range
  change (no full-page flash). Errors: shared ErrorState
  with retry; 403 `tenant.forbidden` should be
  unreachable behind guards but renders honestly if hit.

## 8. Data layer

- Composables per page (`useOverview`, `useTrend`,
  `useCampaigns`, `useCampaignDaily`) over the T8 typed
  client; hand-written DTO types extended for analytics
  (T8 decision 3 revisited: surface grew, but shapes are
  pinned in api-contract; codegen still deferred — note
  in types.ts). No Pinia analytics store: URL is the
  state, composables own fetch lifecycle.
- Cancellation: `AbortController` per composable;
  range/filter change aborts in-flight requests; a
  monotonically increasing request sequence guards
  against out-of-order responses overwriting newer state
  (race test with delayed MSW handlers).
- No client aggregate cache: Redis (T7) is the cache;
  identical in-flight requests deduped only. Org epoch
  change aborts and refetches everything (T8 purge).

### Bugfix 2026-12-21 — deduped request must not carry a caller signal

CI 50802383947: diagnostic sync passed and anomalies
returned 200, but every analytics overview/trend/channels
request 500'd with `TaskCanceled` in EF connection open
(~50 ms) and the KPI poll stayed zero. Root cause was
client-side: `dedupedRequest` created the shared in-flight
promise with the **first caller's** `AbortSignal`. On
dashboard remount / org-epoch bump, the new instance got
the existing promise tied to the old instance's signal;
the old instance's unmount abort then rejected the shared
promise for the new instance too. `load()` suppresses
`AbortError`, so data stayed null with no error and no
retry — and each Playwright reload repeated the pattern.

Fix: the shared underlying request runs with **no caller
signal** (`dedupedRequest(path)`); per-instance stale
protection is the monotonic sequence guard, which already
dropped superseded responses. The per-composable
`AbortController` is removed entirely — a superseded or
unmounted instance simply stops listening (sequence bump),
and the idempotent GET finishing server-side is harmless.
Refcounted abort was rejected as complexity for no
observable gain. Regression test: two `useFetch`
instances on the same path, first unmounts mid-flight,
second still receives data, exactly one network call —
proven failing against the pre-fix code. CI-green
(Playwright KPI poll non-zero) remains the archive gate.

## 9. Tests

- Vitest + MSW fixtures shaped from api-contract/T7
  examples: KPI golden rendering (values, changePct,
  null ratio `—`, spend-neutral colour), trend split
  fixture summing to total, `hasData` gap rendering,
  stale banner on/off, empty states, table
  sort/filter/pagination request params, detail 404,
  range preset computation (yesterday-UTC boundary,
  fake clock), URL state round-trip, race/abort,
  formatting units (money/percent/compaction/null).
- Lint-ban probe for the conversion-point rule.
- Playwright CI smoke extension: seeded login →
  dashboard KPI cards visible with non-placeholder
  values → campaigns → row drill-down daily table.
  CI-only, labelled UNVERIFIED until that run is green;
  MSW evidence proves client logic only, never the
  real API (T8 honesty rule).

## 10. Decisions — RESOLVED 2026-12-21 (all as recommended)

User approved: (1) ECharts modular lazy chunk; (2) presets 7/30/60 +
custom, default 30 ending yesterday UTC; (3) URL query range state;
(4) spend neutral / ROAS+conversions up-good / CPA up-bad;
(5) minimal ad-accounts page in T9; (6) no client cache beyond
in-flight dedupe. Implementation notes: lint bans `Number(...)`
everywhere in `src` except `chartNumbers.ts` (probe-proven);
jsdom test setup uses Node's transferable AbortController so
cancellation is genuinely exercised; Playwright seeded-KPI test
polls the dashboard until Worker sync lands (metrics materialize
via T6 sync, not the seed).

1. **Chart library** — (a) **ECharts, modular
   `echarts/core` imports, lazy route chunk**
   *(recommended)*: richest tooltips/legend/theming,
   dashboard-grade polish, bundle cost contained by
   lazy loading + tree-shaking; (b) Chart.js +
   vue-chartjs: smaller, simpler, weaker split-series
   and theming control; (c) custom SVG: smallest and
   full a11y control, but tooltips/zoom/resize become
   our code to maintain.
2. **Presets/default** — **7/30/60 + custom, default 30
   ending yesterday UTC** *(recommended, matches T7
   default)* vs default 7 (US-4 example) vs explicit
   range required.
3. **Range state** — **URL query** *(recommended:
   shareable, back-button, refresh-safe)* vs Pinia
   store only (lost on refresh, unshareable).
4. **KPI colour semantics** — **spend neutral, ROAS/
   conversions up-good, CPA up-bad** *(recommended)*
   vs all-up-green (misleading for CPA/spend) vs no
   colour at all.
5. **Ad-accounts page** — **minimal page in T9**
   (list/connect/sync/disconnect, §2) *(recommended:
   placeholder promised T9, empty-state CTA needs a
   target, APIs exist)* vs defer + relabel placeholder
   (strict FR-4.1–4.4 scope).
6. **Client caching** — **none beyond in-flight dedupe,
   rely on T7 Redis** *(recommended)* vs Pinia
   per-params cache (staleness/invalidation complexity
   duplicating the server cache).
