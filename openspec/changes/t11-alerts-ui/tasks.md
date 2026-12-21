# T11 tasks — Vue alerts screen

Decisions in design §10 awaiting user approval; implement
only after approval, recording RESOLVED. Backend untouched
expected — stop and report if a gap is found (sensitivity
PATCH is the known candidate, decision 6). CI-only items
ticked as *written* when done, verified when the CI run
covering them is green. Archive only after CI green + user
review.

## 1. Types, formatting, nav correction

- [ ] 1.1 Anomaly DTO types hand-written from T10 contract;
  `DecimalString` for observed/expected/score; status/
  severity/metric string unions with unknown-value tolerance
- [ ] 1.2 Formatting: spend money via org reporting currency
  (`GET /organizations/current` once per org epoch), CTR
  `formatRatioPercent` string math, conversions trimming;
  unit tests incl. boundaries; no float path
- [ ] 1.3 `nav.ts`: Alerts permission `analytics.read` →
  `anomalies.read`; update nav unit test

## 2. Badge store

- [ ] 2.1 `stores/alerts.ts`: open count via
  `status=Open&pageSize=1` total; refresh triggers per
  decision 1; org-epoch clear before refetch; silent failure
- [ ] 2.2 AppShell badge render: hidden at zero / without
  `anomalies.read`; aria-label includes count

## 3. Alerts page

- [ ] 3.1 Route replaces placeholder; list table severity/
  status/metric/campaign+channel/date/observed-vs-expected/
  explanation; server paging; row → campaign detail
- [ ] 3.2 Status/severity filters URL query state, defaults
  per decision 3, invalid fallback + URL correction, page
  reset on filter change
- [ ] 3.3 Loading skeleton, error retry, updating indicator;
  distinguished empty states (no open alerts / filters
  exclude all + clear-filters)
- [ ] 3.4 Data layer via `useFetch`: abort + sequence guard,
  in-flight dedupe, org-epoch refetch; no client cache

## 4. Lifecycle actions

- [ ] 4.1 Action rendering gated `anomalies.write` (Viewer
  read-only, no banner); per-status availability matrix
- [ ] 4.2 Acknowledge one-click; snooze duration picker per
  decision 2 (`snoozeUntilUtc` UTC); dismiss confirm naming
  FP-label consequence
- [ ] 4.3 In-flight disable, server-response row replace,
  row-exit feedback message, badge refresh; 409/404 problem
  shown + page refetch; no optimistic status

## 5. Dashboard summary (decision 4)

- [ ] 5.1 If approved: summary card open/high counts +
  latest explanation + link; hidden at zero / without
  `anomalies.read`; no actions on dashboard
- [ ] 5.2 If deferred: no dashboard change; record decision

## 6. Tests and CI

- [ ] 6.1 Vitest/MSW: golden list, formatting per metric,
  filter URL round-trip/fallback/default, permission-gated
  actions, ack/snooze/dismiss flows, 409 refetch, badge
  count/hide/aria, org-switch purge, race/abort
- [ ] 6.2 Playwright smoke extension: seeded Org A alerts
  visible after sync (2 High) → acknowledge → badge/row
  update (CI-only, UNVERIFIED until green)
- [ ] 6.3 Web CI job green; bundle note if chunk changes

## 7. Docs and close-out

- [ ] 7.1 README roadmap/status; HomeView copy if it names
  alerts placeholder; api-contract unchanged unless gap
  found (stop and report)
- [ ] 7.2 `openspec validate --all` passes; decisions
  recorded RESOLVED in design §10
- [ ] 7.3 Archive change — only after CI green + user review
