# T11 design — Vue alerts screen

Status: APPROVED 2026-12-21 — all six §10 decisions RESOLVED
as recommended; implemented as designed (verification §12).
Ground verified in repo 2026-12-21: T10 API as implemented
(`AnomalyDto` fields, filters, state machine, permissions),
`web/src/lib/nav.ts` Alerts gated on `analytics.read`,
`PATCH /organizations/current` absent (GET only, returns
`sensitivity`), `useFetch` race/abort/dedupe + org-epoch
remount (`AppShell` `RouterView :key=auth.orgKey`), T9
formatting helpers in `web/src/lib/money.ts`/`format.ts`,
seeded Org A has exactly 2 of the 3 seeded alerts (Google
Spend day 52, Meta Ctr day 55; Org B Amazon Conversions
day 57 is the third).

## 1. Boundary

Backlog T11 is FR-5.2 (alert records metric, campaign,
observed vs expected, severity, explanation) + FR-5.3
(acknowledge/snooze/dismiss) presentation over the T10 API.
No backend change expected. Dashboard summary (decision 4)
is the only touch outside `/alerts` + nav; it consumes the
same list endpoint. Sensitivity (FR-5.4, priority C) is
decision 6 — recommended out, because the write endpoint
does not exist and inventing it here widens T11 into a
backend task.

## 2. Page and list

`/alerts` replaces the placeholder route; `auth-org` access
unchanged. Server-paged table (pageSize 20, T7 caps),
server sort only (metricDate desc, severity desc, id — T10
default; no client sort controls in v1, decision 3). Columns:

- Severity badge (High/Medium; Low reserved, rendered if it
  ever appears), status chip (Open/Acknowledged/Snoozed/
  Dismissed; snoozed shows until-date).
- Metric label (Spend/CTR/Conversions), campaign name +
  channel, metricDate.
- Observed vs expected (§5 formatting), explanation text
  verbatim from API.
- Actions column per §4, only with `anomalies.write`.

Row click → campaign detail (`/campaigns/:id`, T9) — the
drill-down already exists; no alert detail page. Loading
skeleton, error state with retry, updating indicator on
refetch (T9 patterns, shared components). Empty states
distinguished: no alerts at all under current filters
("No open alerts" when status=Open — the good outcome, copy
says so) vs filters excluding everything (offer clear
filters). A Viewer sees the full list read-only; absence of
actions is not an error state and gets no banner.

## 3. Filters and URL state

Status and severity filters in URL query (`?status=Open&
severity=High&page=2`), T9 decision-3 pattern: shareable,
back-button correct, invalid values fall back to defaults
with URL correction. Default per decision 3. Status options:
Open / Acknowledged / Snoozed / Dismissed / All; severity:
All / High / Medium. Filter change resets page to 1.
Date-range and campaign filters exist in the API but get no
UI in v1 (campaign arrives via drill-down link context only
if decision 4's summary links filtered — it links plain
`/alerts`). Range state from T9 (`from`/`to`) is *not*
shared here: alert metricDates are event dates, not an
analytics range; inheriting the dashboard range would hide
alerts silently. URL params are namespaced by page, no
collision.

## 4. Lifecycle actions

Rendered only when `permissions` includes `anomalies.write`
(Analyst+; first screen where Analyst ≠ Viewer is visible).
Hiding is UX; API 403s regardless (T10 tested).

- **Acknowledge**: one click, no confirm (idempotent
  server-side; reversible in effect by snooze/dismiss).
  Available on Open/Snoozed.
- **Snooze**: duration picker per decision 2; client computes
  `snoozeUntilUtc = now + duration` (UTC ISO), server
  validates future/≤90d. Available on Open/Acknowledged.
  Snoozed rows show until-date; re-snooze not offered (ack
  or dismiss instead — matches state machine ergonomics).
- **Dismiss**: confirm dialog naming the consequence
  ("Dismiss as false positive? This labels the alert for
  detector tuning and cannot be undone from here.") —
  dismissal is an FP label (FR-5.3), the one irreversible-
  feeling action. Available on any non-Dismissed.

Action flow: disable row actions while in flight
(double-submit guard, T8 pattern); on 200 replace the row
with the returned DTO and refresh badge count; if the new
status exits the current filter (e.g. ack under status=Open),
row leaves the list with a transient confirmation message —
never silently vanish without feedback. On 409
`anomaly.already_dismissed` (raced another user): show the
problem detail, refetch the page. On identical-404: same,
refetch (row is gone or not ours — UI does not distinguish,
T3 rule). No optimistic status invention.

## 5. Formatting observed/expected/score

Decimal strings end to end; `parseFloat`/`Number()` bans
unchanged, no chart conversion needed (no chart on this
page). Per metric:

- **Spend**: money in org reporting currency. `AnomalyDto`
  has no currency field; fetch `GET /organizations/current`
  once per org epoch (`organizations.current.read`, Viewer+)
  for `reportingCurrency` (+ `sensitivity`, unused unless
  decision 6 flips). `formatMoney` string math (T9).
- **CTR**: observed/expected are fractions (detector median
  formatted `0.0000`); render percent by decimal-string
  point shift (×100 as string math) with 2dp — new
  `formatRatioPercent` helper, unit-tested incl. values
  ≥1 and tiny fractions; never via float.
- **Conversions**: grouped decimal, trailing zeros trimmed
  by string rules.
- **Score**: 1dp from string, labelled "robust score" only
  inside explanation (already there); column shows
  observed/expected, score not a separate column in v1.

Unknown metric value from API renders label + raw strings —
forward-compatible, no crash.

## 6. Nav badge

Open count on the Alerts nav item: `GET
/anomalies?status=Open&page=1&pageSize=1`, read `total`.
State in a small Pinia store (`stores/alerts.ts`) so shell,
alerts page, and dashboard summary share one count; org
epoch bump clears it before refetch (no cross-org count
flash — T8 purge rule). Hidden when zero or without
`anomalies.read`; badge failure is silent (nav must never
break on a count fetch; next refresh retries). Refresh
triggers per decision 1. `aria-label` on the nav link
includes count ("Alerts, 3 open") — badge is not
colour/number-only for screen readers. Nav permission
corrected `analytics.read` → `anomalies.read` in `nav.ts`
(+ its unit test).

## 7. Dashboard summary (decision 4)

If approved: compact card on `/dashboard` above Trend —
open count, high-severity open count, latest open alert's
explanation + campaign, link to `/alerts`. Data from the
same list endpoint (`status=Open&pageSize=1` for total +
latest item; high count via `severity=High` total — two
cheap calls, deduped by `useFetch`). Hidden entirely when
zero open (no empty card nagging) and without
`anomalies.read`. It is a summary, not a second alerts UI:
no actions on the dashboard.

## 8. Data layer

Per-page composables over T8 client + T9 `useFetch`
(AbortController + sequence guard + in-flight dedupe, org-
epoch refetch/remount). No client cache beyond dedupe (T9
decision 6 stands; badge store holds a count, not alert
rows, and is invalidated on every action/refresh trigger).
Mutations via typed client with correlation ID; problem
details rendered through existing `ApiProblem` handling.

## 9. Tests

- Vitest/MSW golden: list rendering from fixture DTOs
  (severity/status chips, observed/expected per metric
  incl. CTR percent string math, explanation verbatim),
  filter URL round-trip + invalid fallback, default filter,
  action visibility by permission (Viewer none, Analyst
  all), ack/snooze/dismiss flows incl. confirm, row-exit
  feedback, 409 refetch path, badge count/hide/aria, org-
  switch purge, race/abort on filter change.
- Formatting units: `formatRatioPercent` boundaries,
  conversions trimming, spend currency from org fetch.
- Playwright CI smoke extension (CI-only, UNVERIFIED until
  green): seeded login (Org A owner) → wait for sync →
  `/alerts` shows the 2 Org A seeded alerts (Spend + CTR,
  High) → acknowledge one → badge decrements / row exits
  Open filter. Depends on first-sync tick fix in CI; poll
  with timeout like KPI smoke, exact count asserted only
  after alerts appear (never assert absence early).
- Backend untouched; if a gap is found, stop and report.

## 10. Decisions (recommendation first)

1. **Badge refresh** — fetch on shell mount, org switch,
   route change into shell pages, and after any lifecycle
   action; **no polling** (alerts are daily-cadence; a 60s
   poll buys nothing and T9 scope-out already rejected
   real-time) vs 60s interval polling vs fetch-on-nav only
   (stale while sitting on dashboard).
2. **Snooze durations** — presets **1 / 3 / 7 / 30 days**
   (covers weekend, investigation, monthly cycle; within
   API 90d cap) vs custom datetime picker (more code,
   timezone footguns, no requirement) vs single 7-day.
3. **Default filter/sort** — **status=Open default**, server
   sort metricDate desc + severity desc, All statuses one
   click away vs default All (dismissed noise buries open
   work) vs severity-first sort (API does not offer it;
   client sort of one page would lie).
4. **Dashboard integration** — **summary card in T11**
   (open/high counts + latest + link, hidden at zero) vs
   alerts page + badge only (dashboard stays pure analytics;
   US-6 reaction path one click longer).
5. **Bulk actions** — **out**: no bulk API; client loop
   would fake atomicity and blur per-alert audit/FP labels;
   seeded volume is 3, real volume unknown vs bulk
   ack/dismiss via N calls with partial-failure UI.
6. **Sensitivity settings UI** — **out of T11**: FR-5.4 is
   priority C and `PATCH /organizations/current` does not
   exist; doing it here means backend endpoint + permission
   decision (Admin+? Owner?) + audit inside a UI task.
   Defer to a settings task that also covers name/currency
   PATCH vs implement PATCH + sensitivity select now
   (small backend, but scope + security decision inside T11).

## 11. Scope out / forbidden

As proposal: sensitivity UI/PATCH (decision 6), bulk
(decision 5), delivery channels, websockets/polling
(decision 1), alert detail page, date/campaign filter UI,
archiving T4–T10. Forbidden: client anomaly computation,
float formatting, authz-by-hiding claims, tenant from
client, optimistic invented status.

## 12. Verification record (2026-12-21, local)

Implemented as designed; all six decisions RESOLVED as
recommended (badge fetch on mount/org-switch/route/action, no
polling; snooze presets 1/3/7/30d; default status=Open server
sort; dashboard summary card hidden at zero; no bulk; no
sensitivity UI). Nav permission corrected `analytics.read` →
`anomalies.read`. Backend untouched — no `src/`/`tests/`
changes; T10 endpoints consumed as-is, no gap found.

Receipts: Vitest 52/52 (33 prior + 18 new alerts + 1 nav),
ESLint clean `--max-warnings 0`, `vue-tsc` clean, Vite build
clean (main bundle 116 kB / 45 kB gzip; AlertsView lazy chunk
7.9 kB), `openspec validate --all` 12 passed 0 failed
(2 pre-existing tenant-context warnings).

Notes/deviations: none from the approved design. Row exit is
applied from the returned DTO (replace/remove + total adjust)
with a transient notice; 409/404 show the problem and refetch.
Playwright seeded-alerts smoke is written with retry-relative
count assertions (ack mutates seeded state) and is CI-only —
UNVERIFIED until a green compose run. MSW/Vitest evidence
proves client logic only, never the real API. T4–T11 remain
unarchived until CI green + user review.
