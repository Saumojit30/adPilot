# T10 tasks — anomaly detector and alerts API

## 1. Decisions and groundwork

- [ ] 1.1 Record the seven open decisions RESOLVED in
      proposal.md/design.md as approved (rule set+thresholds,
      baseline, trigger, dedupe/re-fire, severity bands, ack
      permissions, evaluation-date semantics); note ADR-007
      same-weekday deferral and US-6 average-vs-median wording
      in docs.
- [ ] 1.2 Migration: `UX_Anomaly_Dedupe` unique
      (OrganizationId, CampaignId, MetricName, MetricDate) +
      `SnoozedUntilUtc`; regenerate offline script; verify RLS
      predicate counts unchanged (14 FILTER / 28 BLOCK).

## 2. Detector core (pure)

- [ ] 2.1 `AnomalyDetector` in Application: trailing-14-day
      median/MAD baseline excluding evaluated day, ≥10 data
      days, MAD=0 fallback, decimal-only math, CTR undefined
      on zero impressions.
- [ ] 2.2 Three directional rules with dual relative+z gates,
      Medium/High bands, sensitivity-scaled z gate,
      minimum-volume guards, invariant plain-language
      explanations (design §2).
- [ ] 2.3 Unit tests: each rule fires at seeded magnitudes
      with pinned severity; weekend −20% and +10% noise never
      fire at any sensitivity; paused zero-tail silent;
      warm-up <10 days silent; MAD=0 flat-series spike fires
      via fallback, flat-series normal day does not; CTR event
      shape (spend+conversions 0.40×) yields exactly one
      finding; decimal exactness (no float drift in observed/
      expected/score).

## 3. Evaluation service and triggers

- [ ] 3.1 Evaluation service: load account/org series in one
      query, run detector per campaign, upsert findings per
      design §5 (insert Open / update Open / never touch
      Acknowledged-Snoozed-Dismissed / auto-resolve cleared
      Open), one transaction, audit fail-closed, unique-index
      race re-read.
- [ ] 3.2 Composite sync-completion hook (cache invalidation
      then anomaly evaluation, isolated failures) wired in Api
      and Worker; window = sync window + 14-day baseline
      shadow (design §4).
- [ ] 3.3 Worker hourly safety-net sweep: trailing 7 days per
      org, per-org scope/fresh DI, failure isolation, snooze
      expiry materialization, `Anomaly:Enabled` config.
- [ ] 3.4 Tests: backfill evaluation finds past-window
      anomalies; re-sync creates zero duplicates and preserves
      dismissed/acknowledged status; restated-clearing data
      auto-resolves Open with system actor; hook failure never
      fails sync; sweep heals a missed hook evaluation;
      concurrent hook+sweep yields one row.

## 4. Permissions and API

- [ ] 4.1 `anomalies.read` (Viewer+) / `anomalies.write`
      (Analyst+) in permission map + policies; role×permission
      matrix test extended (Analyst≠Viewer first split);
      ungated-endpoint and DTO-tenant-field scans cover new
      actions.
- [ ] 4.2 `GET /api/v1/anomalies`: paging, status/severity/
      from/to/campaignId filters with T7-style validation,
      decimal-string observed/expected/score, lazy snooze
      expiry on read, default sort metricDate desc.
- [ ] 4.3 Acknowledge/snooze/dismiss endpoints per design §6:
      state machine, idempotent repeats, 409 on dismissed
      ack/snooze, snooze-until validation (future, ≤90d),
      audit rows same-transaction.
- [ ] 4.4 API tests: Viewer read 200 / write 403, Analyst
      write 200, cross-tenant id identical 404, no-org token
      403, filter/sort/paging correctness, decimal strings
      exact, audit rows written and fail-closed (fault
      injection).

## 5. Seeded acceptance and integration

- [ ] 5.1 Seeded end-to-end acceptance (design §8): exactly 3
      alerts with pinned org/campaign/metric/day/severity,
      zero weekend/noise/paused/other alerts, over the real
      generator + normalizer path.
- [ ] 5.2 Integration tests (Testcontainers, skip locally):
      dedupe unique index + concurrent evaluation under RLS,
      cross-tenant invisibility of alerts and detector input,
      migration applies on fresh database.
- [ ] 5.3 Reqnroll US-6 scenarios: 3× spend ⇒ High alert with
      observed/expected; normal variation ⇒ no alert; dismiss
      stored as label and not re-fired.

## 6. Docs and verification

- [ ] 6.1 README status/built/roadmap + api-contract anomalies
      section reconciled with implemented shapes; task-backlog
      T10 status.
- [ ] 6.2 Full verification: build 0/0 warnings-as-errors,
      exact unit/specs/integration counts, openspec validate
      --all, working tree clean, deviations and CI-only
      unverified list recorded.
- [ ] 6.3 Archive change after CI green + user review
      (deliberately open until then).
