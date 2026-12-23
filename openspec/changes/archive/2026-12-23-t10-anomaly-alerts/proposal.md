# T10 — Anomaly detector and alerts API

Status: APPROVED 2026-12-21 — all seven open decisions RESOLVED
as recommended (user: "Approve recommendations, implement T10").
Implemented under this change; archive after CI green + review. Backlog task T10 in
`docs/task-backlog.md` (depends on T6; FR-5.1 to 5.3; done when
"Seeded anomalies found, no false alerts on weekends").
T0–T9 implemented; T0–T7 CI-verified, T8/T9 pushed with
compose-smoke failures diagnosed and fixed locally (seed-retry
`755e125`, e2e locator `0bad23b`, CI re-verification pending).
T4–T9 unarchived. One change per task (user instruction
2026-12-20).

## Why

The platform ingests (T6) and reports (T7/T9), but nothing
watches. FR-5.1–5.3 / US-6: a daily job scores each campaign
metric against its own recent baseline and flags large
deviations; each alert records metric, campaign, observed vs
expected, severity and a plain-language explanation; users
acknowledge, snooze or dismiss, and dismissals are stored as
false-positive labels. The seeded dataset already contains the
acceptance test (data-model): spend ×3 on day 52 (Org A Google
Brand Search), CTR −60% on day 55 (Org A Meta Prospecting),
conversions → 0 on day 57 (Org B Amazon Sponsored Products),
with weekend dips (−20% every Sat/Sun) and a +10% noise day
(Org C, day 50) as must-not-alert controls. The detector is
judged on exactly this: all three found, neither control
flagged. T11 (Vue alerts screen) and T12 (MCP `list_anomalies`)
both consume this API.

## What changes

Per `docs/task-backlog.md` T10, `docs/prd.md` FR-5.1–5.3
(FR-5.4 sensitivity is Could), US-6, success metric "≥80%
recall, <20% false alerts on injected spikes",
`docs/architecture.md` anomaly job + ADR-007 (rolling median +
MAD, robust z-score, severity bands; statistical before ML),
`docs/data-model.md` Anomaly entity + seeded-anomaly table,
`docs/api-contract.md` Anomalies catalogue (GET /anomalies
Viewer; acknowledge/snooze/dismiss Analyst) and example payload
(decimal-string observed/expected, explanation naming the
14-day median and robust score):

- **Detector** (pure, decimal-exact): three directional rules —
  spend spike up, CTR drop, conversions collapse — each scored
  against the trailing 14-day median/MAD baseline excluding the
  evaluated day, gated by both relative deviation and robust
  z-score, with minimum-volume guards. No ML (ADR-007).
- **Trigger**: post-sync via the T6 `ISyncCompletionHook` seam
  (composed with T7 cache invalidation), evaluating every date
  in the sync window — the seeded anomalies sit at days 52/55/57
  of a 60-day backfill, so latest-day-only evaluation would miss
  them by construction.
- **Dedupe/idempotency**: unique key (organization, campaign,
  metric, metric date); re-sync/restated data updates an Open
  alert in place, never duplicates, never resurrects an
  acknowledged/snoozed/dismissed one.
- **Lifecycle API**: `GET /api/v1/anomalies` (paged; status,
  severity, from, to filters), `POST /anomalies/{id}/acknowledge`,
  `/snooze`, `/dismiss` — new permissions `anomalies.read`
  (Viewer+) and `anomalies.write` (Analyst+), cross-tenant
  identical 404, audit rows fail-closed.
- **Migration**: dedupe unique index + `SnoozedUntilUtc` column
  (the T1 entity has status/severity/observed/expected/score/
  explanation/resolved-by/at but no snooze-until and no dedupe
  key). Offline script regenerated; RLS predicates unchanged
  (Anomaly is already one of the 14 protected tables).

## Open decisions (recommendation first) — all RESOLVED as recommended

1. **Rule set + thresholds** — three directional rules only
   (spend-up, CTR-down, conversions-collapse), dual gate
   (relative deviation AND robust z), Medium/High bands as
   pinned in design §2; org `Sensitivity` (FR-5.4, field
   already exists) scales the z gate. Alternatives: score every
   MetricName both directions (alert spam: the seeded CTR event
   also drops spend/conversions 60%, so undirected rules triple-
   alert one root cause); single-gate z-only (tiny-MAD false
   positives).
2. **Baseline** — trailing 14 calendar days excluding the
   evaluated day, median + MAD, minimum 10 data days, MAD=0
   falls back to the relative gate plus a minimum absolute
   delta. Same-weekday comparison (ADR-007's v1 note) deferred:
   4 samples is a noisy median, and directional rules +
   relative gates already absorb the −20% weekend dip; record
   the deferral against ADR-007. Alternative: mean/stddev
   (US-6 says "14-day average" colloquially; ADR-007 and the
   API example both pin median — median wins).
3. **Trigger** — post-sync hook evaluating the full sync window
   (plus 14 days after it, since restated days enter later
   baselines), composed with cache invalidation; plus an hourly
   Worker safety-net sweep of the trailing 7 days per org
   (dedupe makes it idempotent) so a hook failure self-heals.
   Alternatives: hook only (a failed hook on backfill loses
   seeded anomalies until the next full sync); nightly batch
   only (alerts lag a day behind sync, contradicts
   architecture "after success … an anomaly job is queued").
4. **Dedupe + re-fire** — unique (org, campaign, metric, date);
   re-evaluation updates Open alerts in place; acknowledged/
   snoozed/dismissed are never resurrected or rewritten for that
   date; a new date is a new alert. If restated data clears the
   condition, an Open alert auto-dismisses with system actor
   (ResolvedBy null — distinguishable from a user false-positive
   label). Alternatives: keep stale Open alerts after restatement
   (alerts that no longer describe reality); delete them (loses
   audit trail).
5. **Severity** — Medium/High only in v1 (Low reserved in the
   enum): spend ≥1.8× median Medium, ≥2.5× High (seeded ×3 →
   High per US-6); CTR ≤0.60× Medium, ≤0.45× High (seeded 0.40×
   → High, data-model allows Medium or High); conversions
   ≤0.35× Medium, ≤0.20× High (seeded 0 → High; the CTR event's
   0.40× conversions deliberately does not double-alert).
6. **Ack permissions** — `anomalies.read` Viewer+,
   `anomalies.write` Analyst+ per catalogue roles V/A and PRD
   role table (Analyst acknowledges). This is the first
   permission separating Analyst from Viewer. Alternative:
   Admin+ write (contradicts catalogue + PRD).
7. **Evaluation-date semantics** — every date in the sync
   window with a sufficient baseline, not just the latest
   complete day; dates are account-local platform dates as
   stored (T6), no timezone shifting. Alternative: latest-day
   only (misses seeded anomalies in backfill — acceptance
   impossible).

## Scope out

- Vue alerts screen (T11), MCP `list_anomalies` (T12), email/
  webhook delivery (M8, Phase 2 design-only), budget/pacing
  alerts (FR-7.4, T16), ML/seasonality models (ADR-007 later
  phase), sensitivity settings UI (FR-5.4 Could; the field and
  detector wiring only), archiving T4–T9.

## Forbidden shortcuts

- ML/black-box scoring, float money or ratio math (decimal
  end-to-end; CTR is a decimal division, never double).
- Cross-tenant reads or client-supplied tenant; detector runs
  inside per-org tenant scope like every Worker job.
- Duplicate alerts on re-sync, resurrecting dismissed alerts,
  or weakening the seeded acceptance (3 fire with pinned
  severities, weekend + noise controls silent) to make a
  threshold pass — thresholds move, acceptance doesn't.
- Alerting on undirected deviations that triple-report one
  root cause; clamping/skipping inconvenient metric days.
