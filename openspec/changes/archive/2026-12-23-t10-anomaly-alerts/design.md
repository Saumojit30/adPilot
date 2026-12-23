# T10 design — anomaly detector and alerts API

Decisions referenced as (decision N) are the open questions in
proposal.md; all seven RESOLVED as recommended, approved
2026-12-21.

## 1. Existing ground (verified in repo)

- `Anomaly` entity (T1): Id, OrganizationId, CampaignId,
  MetricName (enum incl. Spend/Ctr/Conversions), MetricDate,
  Observed/Expected/Score `decimal(18,4)`, Severity
  (Low/Medium/High), Status (Open/Acknowledged/Snoozed/
  Dismissed), Explanation (≤1000), ResolvedBy/ResolvedUtc;
  composite tenant FK to Campaign; `IX_Anomaly_Org_Status`
  (org, status, metricDate desc); check constraints on enums
  and Score ≥ 0. Already RLS-protected + EF-filtered (14-table
  set). Missing: dedupe unique key, snooze-until.
- `Organization.Sensitivity` (Low/Medium/High, FR-5.4) exists
  and is settable at org creation; nothing consumes it yet.
- Permissions today: no anomalies.*; Analyst currently equals
  Viewer in the role map. Catalogue: GET /anomalies role V,
  acknowledge/snooze/dismiss role A.
- `ISyncCompletionHook` (T6 seam): currently replaced by T7
  `CacheInvalidationSyncHook` in Api+Worker; hook failure never
  fails a committed sync; signature carries org/account/syncRun
  ids, and SyncRun stores FromDate/ToDate.
- Seeded generator (T5): 60-day window, weekend spend ×0.80,
  noise ±10%, trend +0.1%/day; anomalies keyed to seed external
  ids — day 52 Org A Google campaign 0 spend ×3 (derived metrics
  follow), day 55 Org A Meta campaign 0 clicks/conversions/
  spend/value ×0.4 with impressions held (CTR ×0.4), day 57
  Org B Amazon campaign 0 conversions+value → 0 with spend
  continuing; control day 50 Org C Google campaign 0 spend
  ×1.1. One Paused campaign per account: zero spend last 14
  days. Base spends 140–680/day; conversions baselines well
  above single digits.

## 2. Detector rules (decision 1, 5)

Pure function in Application (`AnomalyDetector`): input is one
campaign's daily series (date, reporting spend, impressions,
clicks, conversions) plus sensitivity; output is zero or more
findings (metric, date, observed, expected=baseline median,
score=robust z, severity, explanation). No I/O, no clock, no
floats — decimal throughout, CTR = clicks/impressions as
decimal division (impressions 0 ⇒ CTR undefined, day skipped
for CTR, never 0).

Three directional rules, each requiring BOTH gates:

| Rule | Relative gate (Medium / High) | Direction |
|---|---|---|
| Spend spike | observed ≥ 1.8× / ≥ 2.5× median | up only |
| CTR drop | observed ≤ 0.60× / ≤ 0.45× median | down only |
| Conversions collapse | observed ≤ 0.35× / ≤ 0.20× median | down only |

Robust z = 0.6745 × |observed − median| / MAD (decimal;
0.6745 as decimal literal), gate z ≥ 3.5 at Medium sensitivity,
≥ 5.0 Low, ≥ 2.5 High (decision 1: Sensitivity scales only the
z gate, relative gates fixed — weekend −20% can never pass a
relative gate at any sensitivity). Severity is the higher band
whose relative gate passes; z gates firing at all.

Why directional: the seeded CTR event mechanically drops spend
and conversions to 0.40×. Spend-up-only and conversions ≤0.35×
mean exactly one alert (CTR, High) for that root cause; the
spend ×3 event raises conversions too but no rule fires on
conversions-up; conversions→0 fires only conversions (spend
normal, CTR normal). Expected seeded outcome is therefore
exactly 3 alerts, pinned in §8 — not "at least 3".

Minimum-volume guards (false-positive control, evaluated on
baseline medians): spend rule needs median reporting spend
≥ 50; CTR rule needs median impressions ≥ 1,000 and evaluated-
day impressions ≥ 500; conversions rule needs median
conversions ≥ 5 and evaluated-day reporting spend > 0 (the
"while spend continues" clause — a paused campaign's zero
conversions with zero spend never alerts). Reporting spend =
Spend × stamped FxRate (T7 definition), so thresholds are in
org reporting currency; Observed/Expected stored in that
currency for Spend, unitless ratio for CTR, count for
Conversions — all decimal(18,4), rounded once AwayFromZero at
storage, gates evaluated pre-rounding (T6 rule).

Explanation is generated from the numbers, plain language,
invariant culture, e.g. "Spend was 3.0 times the 14-day median
of 420.00 (robust score 9.1)." / "CTR fell to 0.40 times the
14-day median of 0.0180 (robust score 8.3)." / "Conversions
fell to 0 against a 14-day median of 41.00 while spend
continued (robust score 7.9)." No LLM, no templating beyond
invariant formatting.

## 3. Baseline (decision 2)

For evaluated date D: the 14 calendar days [D−14, D−1],
excluding D. Require ≥10 days with metric rows present (a
missing day is absent data, not zero — T7 hasData semantics);
fewer ⇒ date not evaluated (new campaign warm-up, no alert, no
error). Median of present days (even count: mean of middle
two, decimal); MAD = median of |x − median|. MAD = 0 (flat
series): z is undefined — fall back to relative gate plus
minimum absolute delta (spend ≥ 100 reporting units above
median; CTR ≤ median − 0.005; conversions ≤ median − 5) and
store Score as the relative deviation × 10 capped at 9999
(documented, deterministic). Same-weekday baselines deferred
(ADR-007 note recorded as deferred, not silently dropped):
weekend spend 0.80× fails every relative gate, Monday rebound
≈1.0× median, CTR/conversions weekend ratios move ≤20%.

## 4. Trigger and evaluation window (decisions 3, 7)

Composite sync-completion hook: cache invalidation (T7) then
anomaly evaluation, each isolated — one failing never blocks
the other or the committed sync (existing hook contract).
Evaluation runs in the ambient per-org tenant scope the sync
executor already opened; in Api-triggered manual syncs the
scope is the caller's org, identical code path.

Window: all campaigns of the synced account, dates
[SyncRun.FromDate, min(SyncRun.ToDate + 14 days, latest metric
date)] — the +14 because a restated day enters the baselines
of the following 14 evaluated dates. First backfill therefore
scans the full 60 days and finds days 52/55/57; incremental
syncs rescan the 3-day overlap plus its baseline shadow.
Series loading: one query per account for [FromDate−14,
window end] grouped by campaign in memory (≤6 campaigns ×
~88 days seeded scale; no N+1, no raw SQL needed — EF under
tenant filter, RLS backstop).

Safety net: Worker hourly sweep (same loop as sync; decoupled
from the 1-minute due-check tick 2026-12-21 — sweep runs at most
once per `Anomaly:SweepMinutes`, default 60, tracked in
`SyncScheduler`; see T6 design §12),
`Anomaly:Enabled` default true) re-evaluates trailing 7 days
per org with connected accounts, per-org scope/fresh DI,
failure isolation per org. Dedupe (§5) makes overlap harmless;
this heals hook failures and expires snoozes (§6).

## 5. Dedupe, restatement, re-fire (decision 4)

Migration: `UX_Anomaly_Dedupe` unique (OrganizationId,
CampaignId, MetricName, MetricDate); `SnoozedUntilUtc`
datetime2 null. Offline script regenerated; RLS unchanged.

Upsert semantics per finding, one transaction per evaluation
run (account or org sweep), audit rows in the same transaction
(fail-closed, T4 rule; actor system/null for detector writes):

- No existing row ⇒ insert Open, audit `anomaly.detected`.
- Existing Open ⇒ update Observed/Expected/Score/Severity/
  Explanation in place (restated data), no new audit row
  unless severity escalates (then `anomaly.detected` with
  detail escalated=true).
- Existing Acknowledged/Snoozed/Dismissed ⇒ untouched, ever,
  for that date — dismissal is a false-positive label (FR-5.3)
  and re-firing it would destroy the label's meaning.
- Existing Open but condition no longer holds on re-evaluation
  of that date (restatement cleared it) ⇒ auto-dismiss:
  Status=Dismissed, ResolvedBy=null, ResolvedUtc=now, audit
  `anomaly.auto_resolved`. Null actor distinguishes system
  auto-resolution from a user FP label in later tuning counts.
- Concurrent evaluations (hook + sweep) race on the unique
  index: loser catches the unique violation and re-reads/
  updates — same pattern as T6 queue claim; never a 500,
  never a duplicate.

## 6. Lifecycle API (decision 6)

Permissions: `anomalies.read` Viewer/Analyst/Admin/Owner;
`anomalies.write` Analyst/Admin/Owner (first Analyst≠Viewer
split; matrix test extended, ungated-endpoint scan covers the
new actions). Controllers declare permissions, never roles.

- `GET /api/v1/anomalies` — paged (page/pageSize caps as T7),
  filters status, severity, from, to (metricDate range,
  both-or-neither, ≤366d), optional campaignId; default sort
  metricDate desc, severity desc, id tie-break. Item: id,
  campaignId, campaignName, channel, metric (camelCase string
  as catalogue), metricDate, observed/expected/score as decimal
  strings, severity, status, explanation, snoozedUntilUtc,
  resolvedBy/resolvedUtc. Snoozed alerts whose snooze expired
  read as Open (lazy expiry on read + sweep materializes it).
- `POST /api/v1/anomalies/{id}/acknowledge` — Open/Snoozed ⇒
  Acknowledged, ResolvedBy=caller, ResolvedUtc=now, audit
  `anomaly.acknowledged`. Already Acknowledged ⇒ idempotent
  200. Dismissed ⇒ 409 `anomaly.already_dismissed`.
- `POST /api/v1/anomalies/{id}/snooze` — body
  `{ snoozeUntilUtc }` (future, ≤90 days, else 400
  `validation.failed` field error); Open/Acknowledged ⇒
  Snoozed; audit `anomaly.snoozed`. Dismissed ⇒ 409 as above.
- `POST /api/v1/anomalies/{id}/dismiss` — any non-Dismissed ⇒
  Dismissed (FP label), ResolvedBy=caller; already Dismissed
  idempotent 200; audit `anomaly.dismissed`.
- Cross-tenant or unknown id ⇒ identical 404 (T3 rule);
  no-org token ⇒ 403 `tenant.forbidden`; Viewer write ⇒ 403.
  Tenant never from client input; DTOs carry no org field
  (architecture scan).

## 7. Tenant isolation and audit

Detector, sweep and API all run under ambient tenant scope;
EF global filter + RLS on Anomaly already in place since
T1/T3 — integration tests prove cross-tenant invisibility and
that evaluation in org A cannot see or alert on org B metrics.
Audit actions added to the vocabulary: `anomaly.detected`,
`anomaly.auto_resolved`, `anomaly.acknowledged`,
`anomaly.snoozed`, `anomaly.dismissed`; detail carries metric,
campaign id, severity, observed/expected — never credentials
(none involved). AuditLog-reference scan (T4) covers new code.

## 8. Acceptance: seeded dataset, exact

End-to-end over the real generator + normalizer + detector
(unit/integration, deterministic): seed Orgs A/B/C, sync all
accounts (60-day backfill), evaluate. Exactly 3 alerts total:

1. Org A, Google Brand Search, Spend, day 52, High.
2. Org A, Meta Prospecting, Ctr, day 55, High.
3. Org B, Amazon Sponsored Products, Conversions, day 57, High.

Zero alerts for: every weekend day all campaigns, Org C noise
day 50, paused campaigns' zero tail, all other campaign-days.
Re-sync (idempotent overlap) creates zero new rows and leaves
statuses untouched; dismissing alert 1 then re-syncing does
not resurrect it. This is the backlog done-when plus the
data-model judgement, pinned exactly — if thresholds miss, the
thresholds are wrong, not the acceptance.

## 9. Deviations and notes

- US-6 "14-day average" vs ADR-007/API-example median: median
  implemented; docs note added, PRD wording left as the
  colloquial story text.
- FR-5.4 sensitivity is Could-priority; wiring the existing
  field into the z gate is near-free, settings UI stays out.
- Low severity unused in v1 (bands start at Medium) — a
  deliberate anti-spam choice per PRD risk table ("false
  alarms erode trust: conservative defaults").
- Detector evaluates stored metrics only; raw-payload replay
  (T6) re-triggers via the next sync/sweep, no special path.

## 10. Verification record (2026-12-21, local)

Implemented as designed; all seven decisions RESOLVED as
recommended. No threshold tuning was needed: the seeded
acceptance (§8) passed exactly on the first run — 3 High alerts
(Org A Google Brand Search Spend day 52, Org A Meta Prospecting
Ctr day 55, Org B Amazon Sponsored Products Conversions day 57),
zero weekend/noise/paused/other alerts, over the real
generator + normalizer + scheduler hook path.

Receipts: build 0 warnings / 0 errors (warnings-as-errors);
UnitTests 340/340 (detector units, seeded acceptance,
re-sync/dismissal preservation, restatement auto-resolve,
hook-failure + sweep heal, API lifecycle/permissions/404/409/
snooze expiry/audit fail-closed, permission matrix extended);
Specs 26/26 (3 new US-6 scenarios); Integration 1 passed +
48 skipped locally (Docker absent — dedupe-under-RLS,
concurrent evaluation, cross-tenant invisibility and migration
shape are CI Testcontainers, unverified locally);
`openspec validate --all` 11 passed. Migration
`20261221024328_T10AnomalyDedupeSnooze` (UX_Anomaly_Dedupe +
SnoozedUntilUtc; EF dropped the now-redundant FK index
IX_Anomaly_OrganizationId_CampaignId since the dedupe index
covers its prefix); offline script regenerated, RLS predicates
unchanged (14 FILTER / 28 BLOCK).

Deviations: none from the approved design. Notes: sweep window
is trailing 7 days from the latest metric date (a missed
backfill anomaly older than that heals on the next sync's
full-window evaluation, not the sweep); snooze records
ResolvedBy/ResolvedUtc as the acting user/time per spec §6
scenario wording; idempotent lifecycle repeats write no second
audit row. Archive (task 6.3) stays open until CI green +
user review.
