# T11 — Vue alerts screen

Status: APPROVED 2026-12-21 — all six design §10 decisions
RESOLVED as recommended; implemented locally (see design §12
verification record), CI/Playwright verification pending,
not archived. Backlog task T11 in `docs/task-backlog.md`
(depends on T10, T8; FR-5.2, FR-5.3; done when "Acknowledge,
snooze, dismiss work"). T0–T3 archived/CI-verified; T4–T7
CI-verified; T8/T9 implemented, compose/Playwright verification
in progress (seed + first-sync fixes landed locally, CI run
pending); T10 implemented locally (`fc1d624`), exact seeded
acceptance, CI pending. Archiving T4–T10 is out of scope here.
One change per task (user instruction 2026-12-20).

## Why

T10 built the detector and lifecycle API — exactly 3 seeded
High alerts, dedupe, ack/snooze/dismiss state machine — but
the Alerts nav item still renders the T8 placeholder. An alert
nobody can see or act on does not satisfy US-6 ("alerted to
unusual changes so that I react before budget is wasted") or
FR-5.2/5.3. T11 is the screen: list with observed-vs-expected
and the plain-language explanation, filters, lifecycle actions
gated on `anomalies.write`, an open-count nav badge, and a
dashboard summary so alerts surface where users already look.

Two facts verified in-repo shape the scope:

- **Nav permission is wrong today**: `web/src/lib/nav.ts`
  gates Alerts on `analytics.read` (T8 placeholder era). T10
  added `anomalies.read` (Viewer+) / `anomalies.write`
  (Analyst+); T11 corrects the nav gate. Same roles hold both
  read permissions, so no visible change — but the contract
  must name the right permission before they ever diverge.
- **No sensitivity write API exists**: `docs/api-contract.md`
  lists `PATCH /organizations/current` (name, currency,
  sensitivity; FR-5.4, priority C) but only the GET is
  implemented (T4); it returns `sensitivity`, nothing updates
  it. Sensitivity UI is therefore a scope decision (§10.6),
  not a form over an existing endpoint.

## What changes

Per `docs/task-backlog.md` T11, `docs/prd.md` FR-5.2/5.3,
US-6, T10 design §6 (list filters/paging/sort, decimal-string
observed/expected/score, lazy snooze expiry, 409
`anomaly.already_dismissed`, identical-404, permissions), T8
design (shell, permission nav, org epoch purge,
`DecimalString`, `parseFloat`/`Number()` bans), T9 design
(URL query state, `useFetch` race/abort/dedupe, formatting
helpers, empty/loading/error components):

- **Alerts page** (`/alerts`, replacing placeholder): list of
  severity, status, metric, campaign + channel, metricDate,
  observed vs expected, explanation; status/severity filters
  in URL query state; server paging; lifecycle actions
  (acknowledge / snooze with duration picker / dismiss with
  confirm) rendered only with `anomalies.write`, enforced
  server-side regardless.
- **Nav badge**: open-alert count on the Alerts nav item,
  refreshed per decision 1; hidden at zero and without
  `anomalies.read`.
- **Dashboard summary** per decision 4: open/high counts +
  latest alert linking to `/alerts`.
- **Formatting discipline**: observed/expected/score are
  decimal strings end to end; spend formatted as money in the
  org reporting currency (from `GET /organizations/current`
  — `AnomalyDto` carries no currency), CTR fraction rendered
  as percent by string math, conversions grouped decimal.
  No float anywhere in the path.
- **Tests**: Vitest/MSW golden rendering + action flows,
  badge/store units, Playwright CI smoke extension (seeded
  alerts visible after sync → acknowledge flow), labelled
  CI-only until that run is green.

New capability `alerts-ui` rather than extending
`anomaly-alerts` (T10's detector/API contract) or `dashboard`
(T9 analytics presentation): this is the alert presentation +
lifecycle-action contract T14 reports may cite. Baseline
specs untouched; no backend change is expected — T10's
endpoints are consumed as-is. If implementation finds a
backend gap, it stops and reports instead of silently
widening scope (sensitivity PATCH is the known candidate,
decision 6).

## Scope out

Sensitivity settings UI + `PATCH /organizations/current`
backend (decision 6; FR-5.4 priority C), bulk actions
(decision 5), email/webhook delivery, real-time push/
websockets, alert detail page (list row carries everything
FR-5.2 records; campaign drill-down already exists in T9),
members/audit UI, invitation accept page (recorded T8 gap),
archiving T4–T10.

## Forbidden shortcuts

- No client-side anomaly computation: no deviation, ratio,
  score, or severity derived in the browser; the explanation
  and observed/expected render from API values only.
- No float formatting of observed/expected/score:
  `parseFloat`/`Number()` bans (T8/T9) apply unchanged;
  percent/money rendering is string math over the decimal
  strings.
- No authz-by-hiding claims: hiding actions/badge is UX;
  `anomalies.read`/`anomalies.write` enforce server-side
  (Viewer write attempt ⇒ 403, tested at API level in T10).
- No tenant identifier from client state in any request
  (T3/T8 rule); org switch purges badge + list via org epoch.
- No fake/optimistic state that can lie: after an action the
  row reflects the server response (or a refetch), never a
  locally invented status; 409/404 surface as errors, not
  silent success.
