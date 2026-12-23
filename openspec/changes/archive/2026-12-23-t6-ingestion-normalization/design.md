# T6 design — normalizer, idempotent ingestion, sync worker

Requirements: FR-3.1–FR-3.5, FR-2.4 (health values), US-3,
NFR-6 (idempotent jobs, retries, failure isolation), NFR-7
(daily freshness). Consumes T5's `IChannelConnector`, typed
errors, fault seam, deterministic generator and AES-GCM
credential path; T3 tenant rules; T4 audit/permission rules.
Six decisions were approved as recommended by the user on
2026-12-20 and are recorded RESOLVED in §10.

## 1. Pipeline shape (architecture §4, made concrete)

Per ad account, per sync run, under an explicit tenant scope
for the account's organization:

1. Claim the queued SyncRun (Queued → Running, §5).
2. Decrypt the credential (single T5 decryption point) and
   resolve the connector by channel.
3. `ListCampaignsAsync` (paged) → upsert Campaign rows by
   `(OrganizationId, AdAccountId, ExternalCampaignId)`.
4. `FetchDailyMetricsAsync(from, to)` (paged): each page's raw
   payloads are written to RawIngestion **before**
   normalization, in their own transaction, so a normalizer bug
   is replayable without re-calling the platform.
5. Normalize every raw row (§2), validate (§6), then upsert
   all metrics for the window in **one transaction** with the
   SyncRun success update, account health update and audit row.
6. On failure: SyncRun Failed + error summary, account
   `lastError` set, audit row; other accounts proceed (§7).

Expected volume v1: 6 campaigns × 60 days = 360 metric rows per
account backfill; incremental ≈ 6 × (overlap+1). Small enough
that correctness, not throughput, drives every choice below;
NFR-5 scale (5M rows/day) is a Phase-3 concern the natural-key
design already accommodates.

## 2. Normalizer (FR-3.2)

Pure functions in Application, one per channel, input
`RawDailyMetric` (platform DTO JSON), output canonical values.
No I/O, no clock, no tenant knowledge — golden-value unit tests
pin every conversion.

| Canonical field | Google | Meta | Amazon |
|---|---|---|---|
| Spend | `cost_micros / 1_000_000` | parse `spend` string, invariant culture | `cost / 100` (cents) |
| Impressions/Clicks | as-is (long) | as-is | as-is |
| Conversions | `conversions` (fractional decimal) | `actions[]` entry `offsite_conversion.fb_pixel_purchase`, parse value | `purchases` (integer → decimal) |
| ConversionValue | `conversions_value` | matching `action_values[]` entry | `attributed_sales` |
| Currency | payload `currency` | payload `currency` | payload `currency` |
| MetricDate | raw row date | raw row date | raw row date |

Rules:

- **Money is decimal end to end.** Micros/cents division is
  exact in decimal; Meta strings parse with
  `decimal.Parse` + `CultureInfo.InvariantCulture` (a
  locale-formatted string must fail, not misparse). Results
  round to `decimal(18,4)` storage with
  `MidpointRounding.AwayFromZero`, applied once at the
  canonical boundary — the same rule T7 aggregates will assume.
- **Missing Meta purchase action = 0 conversions**, not an
  error (real Meta omits zero actions). Unknown extra action
  types are ignored, never summed in — summing all actions is
  the classic Meta double-count bug.
- **Dates are account-local platform dates**, stored as-is
  (T5 pinned this: the mock returns exactly the requested
  dates; timezone conversion is a real-connector concern).
  No org-timezone shifting in T6 — inventing one would move
  the seeded anomaly days and break T10's pinned offsets.
  Recorded explicitly so T7/T10 don't re-litigate.
- **Campaigns:** name/status/daily-budget upserted from
  `ChannelCampaign` (budget already decimal platform units
  from T5). Status changes (Active ↔ Paused) overwrite;
  a campaign absent from a later list is **kept** with its
  history (absence ≠ deletion; purge is T5's explicit path).
- **Seeded anomalies survive normalization unchanged** in
  canonical terms: spend ×3 stays ×3 after micros division,
  CTR −60% is impressions/clicks arithmetic, conversions → 0
  stays 0. A test syncs the seed accounts and asserts the
  three anomaly rows' canonical values against generator
  expectations — T10's acceptance depends on this.

## 3. FX conversion (FR-3.4, decision 1)

Schema already decided the shape: `Spend`/`ConversionValue`
stored in the **original** currency (`Currency` column), with
`FxRate decimal(18,8)` on the row. Direction pinned:
**FxRate = reporting-currency units per 1 original unit**, so
reporting spend = `Spend × FxRate` (T7 computes; T6 only
stamps the rate). Same-currency rows get exactly 1.

V1 rate source: a deterministic seeded/config provider
(`IFxRateProvider`, static table for the seed pairs —
INR↔USD and identity — overridable via configuration), because
there is no real FX feed in scope and demos/tests must be
reproducible. Rate is resolved per (from, to, MetricDate);
v1 table is date-independent, interface is date-aware so a
real feed drops in later. The rate used is stored on the row,
so later rate changes never rewrite history (FR-3.4 "at a
stored rate").

Options for a **missing pair** (e.g. account currency EUR, org
reporting INR, no table entry):

- (a) **Fail the account's sync before any metric write**,
  SyncRun Failed with `fx rate missing: EUR->INR`, health
  `lastError` set *(recommended)* — wrong money is worse than
  stale money; the failure is visible and fixable by config.
- (b) Store rows with FxRate = 1 and a warning — silently
  wrong totals in every dashboard; exactly the spreadsheet
  failure the product exists to kill. Rejected unless the
  user explicitly chooses it.
- (c) Store rows with rate 1 but exclude from reporting until
  rated — needs a flag column + T7 filtering complexity for a
  v1 mock scenario. Phase-3 material.

## 4. Idempotent upsert (FR-3.3)

- **Metrics:** load existing rows for (org, campaign ids,
  window) under the tenant filter, match on natural key,
  insert new / overwrite values + `SyncRunId` + `LoadedUtc`
  on existing, one `SaveChanges` transaction per run.
  `UX_Metric_Natural` is the database floor; the claim rule
  (§5) prevents same-account concurrent runs, so the upsert
  never races itself. EF batch over raw MERGE: 360 rows is
  trivial, EF keeps SQLite-substitute tests honest and the
  tenant filter/stamping rules (T3) in force. Data-model's
  "one MERGE per batch" is noted as the scale path; deviation
  recorded here with reason (portability + guard reuse),
  revisit if a real connector makes windows large.
- **Overwrite, never append:** a restated platform value for
  an existing day replaces the row's values. Row count is
  invariant under re-sync (US-3: backfill twice =
  campaigns × days). A test asserts count **and** value
  equality after run two — no drift, not just no duplicates.
- **Partial windows:** metrics land all-or-nothing per run
  (§1 step 5). A fetch that dies on page 2 writes no metrics;
  raw page 1 persists for replay. The next run re-fetches the
  whole window — idempotency makes restart safe, so resume
  machinery is unjustified in v1.
- **RawIngestion replay:** payloads stored per page with
  SyncRunId + ReceivedUtc. Replay = re-normalize stored
  payloads through the same upsert (internal use case +
  test; no public endpoint in T6). Retention is decision 5.

## 5. Sync orchestration (FR-3.1)

**Endpoints** (api-contract catalogue, role D = Admin+):

| Endpoint | Permission | Behaviour |
|---|---|---|
| `POST /ad-accounts/{id}/sync` | `adaccounts.sync` (new, Admin+) | Queue run; 202 + `{syncRunId, status}` |
| `GET /ad-accounts/{id}/sync-runs` | `adaccounts.sync` (Admin+) | Recent runs, newest first, paged envelope |

Decision 3 covers the permission; catalogue says D for both,
so Analyst/Viewer get 403 (health stays visible to Viewer+
via `GET /ad-accounts`, FR-2.4). Cross-tenant account id →
identical 404 (T3/T5 pattern). Body `{from?, to?}` inclusive
dates, ≤366 days (architecture §3 validation), `from > to`
→ 400 `validation.failed`. Disconnected account → 409
`adaccount.not_connected`; Error-status account may be queued
(manual retry after fixing credentials is the recovery path —
reconnect via T5 rotation first if auth failed).

**Queue + claim.** `SyncRunStatus` gains `Queued` (additive
migration: check-constraint update + filtered unique index
`UX_SyncRun_ActivePerAccount` on `AdAccountId` where Status in
(Queued, Running)). POST inserts a Queued run; if an active
run already exists for the account, POST returns **that** run
with 202 (idempotent queueing — double-clicking Sync is not an
error). Worker claims Queued → Running with a conditional
update (only where Status = Queued); losing the race means
another worker owns it. Stale Running runs (worker died
mid-sync) are reclaimed after a configurable timeout
(default 30 min: marked Failed `worker interrupted`, account
health updated) — otherwise one crash wedges an account
forever behind the unique index.

**Worker discovery.** No cross-tenant query: the scheduler
loops organizations (Organization is the tenant, not
RLS-protected), opens a per-org `ITenantScope` (T3), and
inside it finds queued runs + accounts due for scheduled sync.
V1 scale makes the loop trivial; the shape is the honest one
for RLS. Each account syncs in its own scope/DbContext;
accounts process sequentially per org, orgs sequentially —
parallelism is a config knob later, failure isolation (§7)
matters now. Cancellation honoured between pages/accounts
(T5 contract); shutdown leaves runs Queued/Running for the
stale-reclaim path, never half-written metrics (§4).

**Windows.** Manual with explicit range = exactly that range
(backfill). Manual without range, and scheduled syncs:
first sync (no `lastSyncUtc`) = 60 days ending yesterday
(UTC date; account-local semantics per §2); incremental =
from (last successful ToDate − overlap) to yesterday, overlap
is decision 2. A window already fully covered still runs —
idempotency makes it a no-op value-wise, and US-3 wants the
rerun proven, not skipped.

**Scheduling** is decision 6 (interval/enablement). Whatever
is chosen, scheduled runs are ordinary SyncRuns with
`adaccount.sync_requested` audit actor = system.

## 6. Data-quality guards

Platform data is untrusted input. Before upsert, every
canonical row must satisfy the schema's own rules — spend ≥ 0,
impressions ≥ 0, clicks ≥ 0, clicks ≤ impressions,
conversions ≥ 0, conversion value ≥ 0 (data-model checks).
Violation = **run fails** with the offending campaign/date in
the error summary; no silent clamping, no skipping the row
(a skipped row is a silent hole in totals). The mock generator
never produces violations; guards exist for real connectors
and are tested with hand-built payloads.

Explicitly **not** guards: CTR/CVR/ROAS plausibility (anomalies
are T10's job — a spend ×3 day must ingest cleanly), missing
days inside a window (platforms omit zero days; absence stays
absence, T7 treats missing as no-data, not zero — recorded
for T7), new campaigns mid-window (upsert handles), Paused
campaigns with zero rows (generator's paused campaign syncs
as zeros/absent per mock shape; either is accepted).

Duplicate raw rows for the same campaign-day inside one fetch
(platform bug): last one wins within the run, counted in the
run's DetailJson audit — deterministic, visible, no crash.

## 7. Failure handling (FR-3.5)

Keyed off T5's typed errors, exercised via the fault seam:

- **Transient** (`ConnectorTransientException`): retry the
  failing call with exponential backoff (decision 4 bounds).
  Retries are per-call (a page fetch), not whole-run.
- **Rate-limited** (`ConnectorRateLimitedException`): wait
  `RetryAfter` (capped, decision 4), counts against the same
  retry budget — a platform that only ever rate-limits must
  still terminate the run as Failed, not loop forever.
- **Auth** (`ConnectorAuthException`): no retry. Account
  Status → `Error`, `lastError` = credential rejected,
  SyncRun Failed. Recovery is T5 reconnect/rotation, then
  manual sync. Scheduled syncs skip Error accounts (no retry
  storm against a dead credential, NFR-6).
- **Decrypt failure** (wrong key/tampered ciphertext):
  same shape as auth — account `Error`, run Failed, generic
  error text, no crypto detail, no ciphertext in logs.
- **Exhausted retries / unexpected exception:** SyncRun
  Failed with summary, `lastError` set, `lastSyncUtc`
  **unchanged** (it means last *success* — NFR-7 staleness
  depends on that), audit `adaccount.sync_failed`.
- **Isolation:** one account's failure never stops other
  accounts or orgs (US-3 verbatim); the scheduler catches
  per-account, records, continues. Ingestion failure never
  affects reads (NFR-6) — analytics read committed rows only.
- **Success:** `lastSyncUtc` = finish time, `lastError`
  cleared, Status back to `Connected` (an Error account that
  syncs successfully via manual retry recovers), RowsUpserted
  recorded, audit `adaccount.sync_succeeded`. Redis
  invalidation is T7's seam — T6 leaves a named no-op hook
  (`ISyncCompletionHook`) so T7 wires cache invalidation +
  anomaly queueing (architecture §4) without touching the
  pipeline.

Retry timing uses `TimeProvider` so tests advance a fake
clock — no real sleeps in the suite, backoff sequence asserted
exactly.

## 8. Test plan (honest split)

Local (SQLite substitute — application logic only, never RLS
proof):

- Normalizer golden values per platform: micros, cents,
  Meta string spend + actions extraction (incl. missing
  purchase action = 0, extra actions ignored), invariant
  parsing failure, rounding rule, FX stamping incl.
  same-currency = 1 and missing-pair behaviour (decision 1).
- Idempotency: sync seed account twice → identical row count
  and values; restated value overwrites in place.
- US-3 BDD scenarios (Reqnroll): backfill twice no
  duplicates; Google micros; one account fails, others
  update + health shows failure.
- Fault-seam retries: transient-then-success, RetryAfter
  honoured (fake clock), budget exhaustion, auth → Error +
  no retry, scheduled skip of Error accounts.
- Queue/claim: duplicate POST returns existing run; claim
  race loser backs off; stale Running reclaim.
- Seeded anomalies present with exact canonical values after
  sync; controls (weekend dip, Org C noise) ingest cleanly.
- Data-quality guard violations fail the run visibly.
- Permission matrix rows for `adaccounts.sync`; ungated-
  endpoint scan covers new actions; credential absence from
  logs/responses (scan + smoke grep, T5 pattern).

CI-only (Testcontainers, real SQL Server):

- Upsert + SyncRun + health updates under RLS as app login;
  cross-tenant sync-run invisibility.
- Filtered unique index rejects a second active run at DB
  level under concurrent POSTs; conditional claim race.
- Migration applies on T1+T4 schema (Queued status + index).
- Audit append-only grant for the three new actions.
- Worker per-org loop end-to-end against seeded orgs A/B/C.

## 9. Deviations / docs contradictions flagged

- Architecture §3 "micros and cents converted inside
  connectors" vs §4/US-3 normalizer conversion — already
  resolved in T5 for §4; T6 is where that decision pays off.
- Data-model "one MERGE per batch" vs EF batch upsert (§4) —
  deviation with reason, scale path noted.
- NFR-6 "dead-letter list" = Failed SyncRuns queryable via
  `GET /ad-accounts/{id}/sync-runs` in v1; no separate
  dead-letter table/UI.
- No `Queued` status existed in the T1 enum; T6 adds it
  (additive migration). If implementation finds a way to
  queue without schema change that preserves claim safety,
  it reports the alternative instead of silently diverging.

## 10. Decisions — RESOLVED 2026-12-20 (all recommendations approved)

1. FX missing pair: **(a) fail sync visibly before writes.**
2. Incremental overlap: **(a) 3 days.**
3. Manual sync permission: **(a) new `adaccounts.sync` Admin+.**
4. Retry bounds: **(a) initial + 3 retries, 2s/8s/30s,
   RetryAfter capped 2 min, shared budget.**
5. Raw retention: **(a) per-page store, 30-day Worker purge,
   internal replay.**
6. Scheduled sync: **(a) hourly Worker tick, due when never
   synced or last success >24h, `Sync:Enabled` default true,
   Error accounts skipped.**

Original options, for the record:

1. **FX missing pair** — (a) fail sync visibly before writes
   *(recommended)*; (b) store rate 1 + warning (silently
   wrong totals); (c) store + exclude from reporting (needs
   flag + T7 work). §3.
2. **Incremental overlap window** — platforms restate recent
   days; overlap re-fetches and overwrites. (a) 3 days
   *(recommended: covers typical restatement, trivial cost at
   6 campaigns)*; (b) 0 days (trust first numbers; late
   conversions lost); (c) 7 days (safer, more churn).
3. **Manual sync permission** — catalogue says Admin+ (D).
   (a) new `adaccounts.sync` Admin+ for POST + sync-runs
   *(recommended: matches catalogue, matrix stays explicit)*;
   (b) reuse `adaccounts.write`; (c) Analyst+ (contradicts
   catalogue; sync is an operational action with cost/rate-
   limit consequences).
4. **Retry bounds** — architecture says "retry three times
   with exponential backoff". (a) initial + 3 retries,
   backoff 2s/8s/30s, `RetryAfter` honoured up to a 2-minute
   cap, shared budget *(recommended)*; (b) 3 attempts total,
   fixed 10s; (c) unbounded until success (rejected: wedges
   the scheduler).
5. **Raw payload retention** — data-model says kept 30 days.
   (a) store per page, Worker purges >30 days daily,
   replay internal-only *(recommended)*; (b) keep forever
   (storage growth, stale PII-adjacent payloads); (c) don't
   store (replay story dies, architecture §4 violated).
6. **Scheduled sync** — FR-3.1 daily. (a) Worker tick hourly,
   account due when never synced or last success >24h,
   config `Sync:Enabled` default true, Error accounts
   skipped *(recommended: daily freshness NFR-7 without a
   cron dependency, demo-safe)*; (b) fixed daily cron time
   UTC; (c) manual-only in v1 (FR-3.1 unmet).

## 11. Implementation notes (2026-12-20)

- Additive migration `20261220161818_T6IngestionNormalization`
  exactly as predicted (Queued check-constraint + filtered unique
  index); offline script regenerated (788 lines; 14 FILTER + 28
  BLOCK predicates unchanged).
- Manual sync body is both-dates-or-neither (400 otherwise);
  design §5 did not pin the partial-range case.
- Replay requires the original sync's campaigns to still exist
  (raw rows reference external ids); missing campaigns fail the
  replay visibly rather than recreating placeholder campaigns.
- Worker heartbeat replaced by the sync loop service (task 6.2,
  deliberate replacement, stated here and in README).
- EF batch upsert deviation from data-model MERGE stands as
  designed (§4); duplicate raw rows last-wins counted in the
  sync_succeeded audit detail.
- Verification: build 0/0, UnitTests 256/256 (40 new incl. matrix
  cells), Specs 18/18 (3 US-3 scenarios, SQLite substitute),
  IntegrationTests 1 passed + 40 skipped locally — the 5 new T6
  Testcontainers tests are CI-only and UNVERIFIED until the next
  push. SQLite results prove application logic only, never RLS.

## 12. Amendment 2026-12-21 — due-check tick 1 minute (decision 6)

CI run 50715364178 (T8/T9 compose-smoke): seeded login and shell
passed, but the dashboard KPI poll timed out at 120s ×2 with spend
stuck at 0.00. Cause: the Worker ticked immediately at startup,
before the Api seed completed, saw no due accounts, and slept the
approved hourly interval — seeded (and, in product terms, newly
connected) accounts waited up to an hour for their first sync.

Fix, product-first: decision 6's tick interval changes from hourly
to a **1-minute due-check** (`Sync:TickMinutes`, default 1;
non-positive config falls back to the default, never a busy loop).
The due rule is unchanged (never synced or last success >24h,
Error accounts skipped), so no extra syncs occur — discovery is a
cheap org/account query per tick. 1 minute (not 5) because the
Playwright KPI poll is 120s: worst case tick wait + backfill must
fit inside it. Per-tick/per-org failure isolation is unchanged.

The T10 anomaly safety-net sweep, which rode the hourly tick, is
decoupled: it runs at most once per `Anomaly:SweepMinutes`
(default 60), tracked in `SyncScheduler` and reported as
`AnomalySweepRan` on the tick report, so the 7-day re-evaluation
does not run every minute. Post-sync hook evaluation is unaffected.

Tests: `SyncTickCadenceTests` — tick default/config/fallback,
sweep interval default/config, never-synced account picked up on
the next tick, sweep first-tick/59m/60m cadence under a fake clock.

## 13. Amendment 2026-12-21 — sync poisoning + silent swallows

Seeded KPIs stayed 0.00 in CI runs 50715364178 and 50793379846
even after the §12 tick fix. Diagnosis: if
`CompleteRunSuccessAsync` throws on `SaveChanges`, its pending
metric/audit inserts stay tracked on the scoped DbContext;
`FailRunAsync` reused that context, so recording the failure
retried the poisoned inserts, threw again, and stranded the run
Running. `QueueAsync` then kept returning the active run and the
account never synced until 30-minute stale reclaim. The
scheduler swallowed the escape count-only (no logging), so CI
evidence was just a KPI timeout.

Fixes: (1) `FailRunAsync` clears the change tracker and
re-fetches run/account fresh, so recording a failure can only
write the failure; (2) executor wraps failure-recording — if
even that throws (DB down) it logs and reports Failed, stale
reclaim remains the backstop; (3) scheduler per-org/per-run/
sweep catches and executor failure paths log structured errors
with org/run/account ids (no secrets); (4) CI compose-smoke
gains a pre-Playwright diagnostic polling seeded `lastSyncUtc`
(~180s), dumping sync-runs + Worker logs + overview 30d/60d on
timeout. Regression tests: `SyncPoisoningTests` (poisoned
context → run Failed, poison never lands, next queue creates a
fresh run; scheduler logs per-org failure).
