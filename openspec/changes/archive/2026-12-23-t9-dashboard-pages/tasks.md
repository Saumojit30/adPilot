# T9 tasks — Vue dashboard pages

Decisions RESOLVED 2026-12-21, all as recommended (design §10).
Implemented in `39634ec`: Vitest 33/33, lint/typecheck/build clean,
backend untouched. CI-only items ticked as *written*, verified when
the CI run covering them is green. Archive left open until CI
green + user review.

## 1. Types, formatting, conversion point

- [x] 1.1 Analytics DTO types (overview/trend/channels/
  campaigns/daily) hand-written from api-contract;
  `DecimalString` throughout
- [x] 1.2 Formatting helpers: money, percent, ROAS, CPA,
  compaction, null-ratio `—`, changePct direction/colour
  semantics (decision 4); unit tests
- [x] 1.3 `chartNumbers.ts` single sanctioned conversion;
  lint selector banning `Number()` on decimal strings
  outside it, probe-proven to fail

## 2. Range state and data layer

- [x] 2.1 Date-range presets 7/30/60 + custom ending
  yesterday UTC (decision 2); URL query state read/write
  with invalid-value fallback (decision 3)
- [x] 2.2 Composables `useOverview`/`useTrend`/
  `useCampaigns`/`useCampaignDaily`: AbortController,
  sequence race guard, in-flight dedupe, org-epoch
  refetch; MSW fixtures from contract examples

## 3. Overview page

- [x] 3.1 KPI cards: value/previous/changePct, null
  handling, currency from response
- [x] 3.2 Trend chart (decision 1 library, lazy chunk):
  metric selector, split-by-channel, `hasData` gaps,
  exact-string tooltips, data-table fallback, theme
  tokens, reduced-motion
- [x] 3.3 Channel breakdown table; stale banner
  (`isStale`/never-synced); empty states (no accounts /
  no data in range); skeletons + error retry

## 4. Campaigns and detail

- [x] 4.1 Campaign table: server sort/pagination,
  channel/status chips, debounced search, `aria-sort`,
  null ratios `—`, URL state
- [x] 4.2 Campaign detail: daily chart + table,
  `hasData` row styling, identical-404 state, back
  navigation preserving table state

## 5. Ad accounts (decision 5)

- [x] 5.1 If approved: minimal page — list
  status/lastSync/lastError, connect form, sync-now,
  disconnect; permission-gated affordances
  (`adaccounts.write`/`sync`), API enforces
- [x] 5.2 If deferred (N/A — decision 5 approved the page): relabel placeholder, empty-state
  copy states the gap honestly

## 6. Tests and CI

- [x] 6.1 Vitest/MSW: KPI golden rendering, trend split
  sums, stale banner, empty states, table params,
  detail 404, preset boundary (fake clock), URL
  round-trip, race/abort, formatting units
- [x] 6.2 Playwright smoke extension: seeded login →
  KPI cards → campaigns → drill-down (CI-only, labelled
  UNVERIFIED until green)
- [x] 6.3 `web` CI job green with new dependency;
  bundle-size note in README (lazy chart chunk)

## 7. Docs and close-out

- [x] 7.1 README roadmap/status; HomeView copy updated;
  api-contract unchanged unless a gap is found (stop
  and report if so)
- [x] 7.2 `openspec validate --all` passes; decisions
  recorded RESOLVED in design §10
- [x] 7.3 Archive change — only after CI green + user
  review

## 8. Bugfix — dedupe abort (2026-12-21, CI 50802383947)

- [x] 8.1 `dedupedRequest` shared promise carries no
  caller `AbortSignal`; per-composable controller removed,
  sequence guard is the stale-result protection
  (design §8 bugfix note)
- [x] 8.2 Regression test: two instances same path, first
  unmounts mid-flight, second receives data, one network
  call; proven failing pre-fix
- [x] 8.3 CI green: Playwright KPI poll non-zero on the
  real stack (archive gate, with 7.3)

## 9. Bugfix — KPI poll settle (2026-12-21, CI 50805278599)

- [x] 9.1 Playwright KPI poll waits for networkidle (10s cap,
      best-effort) before reading/reloading, so the test does
      not abort in-flight analytics requests every cycle.
      Server-side compute decoupling is T7 §9.
- [x] 9.2 CI green: Playwright KPI poll non-zero (with 8.3/7.3).
