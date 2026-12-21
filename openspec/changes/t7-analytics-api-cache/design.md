# T7 design — analytics API + Redis cache

Requirements: FR-4.1–FR-4.4, US-4, US-5, NFR-4 (dashboard p95,
cached aggregates, explicit invalidation), NFR-7 (stale >36h),
PRD G2 (isolation at cache layer). Builds on: T3 tenant context +
`TenantScopedSql`, T4 permission matrix, T6 canonical metrics
(FxRate stamped per row, reporting = original × rate; missing
days are absence, not zero rows; `ISyncCompletionHook` seam).

## 1. Endpoints (api-contract Analytics M4, role V)

Base `/api/v1`, permission `analytics.read` (Viewer+; §7).
Tenant from token only (T3); no-org token → 403
`tenant.forbidden` (T3 decision 5); cross-tenant campaign id →
identical 404 (contract rule).

| Endpoint | Params | Response |
|---|---|---|
| `GET /analytics/overview` | `from`, `to` | Range + previousRange, currency, totals (spend, impressions, clicks, conversions, revenue, ctr, cpc, cpm, cvr, cpa, roas) each `{value, previous, changePct}`, `byChannel[]`, `lastSyncUtc`, `isStale`, `asOfUtc` (FR-4.1, example shape) |
| `GET /analytics/trend` | `from`, `to`, `metric`, `groupBy=none\|channel` | Daily points `{date, value}` or per-channel series; channel values sum to total per day (US-4) (FR-4.2) |
| `GET /analytics/channels` | `from`, `to` | One row per channel, same totals block (FR-4.3) |
| `GET /analytics/campaigns` | `from`, `to`, `channel`, `status`, `search`, `sort`, `page`, `pageSize` | Paged envelope `{items, page, pageSize, total}`; item = campaign id/name/channel/status/account + totals block (FR-4.3, US-5) |
| `GET /analytics/campaigns/{id}/daily` | `from`, `to` | Campaign header + daily rows (additive metrics + derived ratios per day) (FR-4.4, US-5) |

`GET /analytics/export` (FR-4.5, priority C) is **deferred**
(proposal): catalogue lists it, backlog T7 scope is FR-4.1–4.4.

Parameter rules (contract conventions + pinned here):

- `from`/`to` inclusive `yyyy-MM-dd`, both or neither, `from ≤ to`,
  range ≤366 days (contract). Violations → 400
  `validation.failed` with field errors. Neither → default range
  (decision 5).
- `metric` whitelist: spend, impressions, clicks, conversions,
  revenue, ctr, cpc, cpm, cvr, cpa, roas. `groupBy` ∈
  {none, channel}. Unknown values → 400, never silently defaulted.
- Campaign filters: `channel` enum (case-insensitive, unknown →
  400), `status` campaign-status enum, `search` substring on name
  (parameterised LIKE with escaped wildcards, length-capped).
- `sort` whitelist: spend, impressions, clicks, conversions,
  revenue, ctr, cpc, cpm, cvr, cpa, roas, name; `-field` descends
  (contract). Default `-spend`. Null ratios sort **last in both
  directions**; tie-break campaign id (stable paging).
- `page` ≥1, `pageSize` default 25 max 100 (contract).
- Granularity is daily only (catalogue); no week/month rollup v1.
- No channel/account filter on overview/trend/channels in v1 —
  catalogue doesn't list one; T9 can request it as a change.

## 2. Response shapes and number formatting

The api-contract conventions table says money is an object
`{amount, currency}`, but its own overview example (which "fixes
field names and shapes") uses decimal **strings** with a top-level
`currency`. Contradiction flagged; design follows the example
(pinned shape wins), and the conventions row is corrected in the
same change. Pinned formatting, decimal end to end, never float:

- Money (spend, revenue, cpc, cpm, cpa): string, 2dp,
  AwayFromZero, in org reporting currency (`currency` field).
  Internal sums keep full decimal precision; rounding is
  presentation-only, applied once at serialization.
- Conversions: decimal string, trailing zeros trimmed (`"1284"`,
  `"12.5"`) — stored decimal(18,4), platforms report fractional.
- Impressions/clicks: JSON integers (bigint sums).
- Ratios: roas/ctr/cvr string 4dp trimmed; ctr/cvr are
  **percent** values (e.g. `"3.2500"` means 3.25%), named `ctrPct`/
  `cvrPct` in DTOs to kill the fraction-vs-percent ambiguity.
- `changePct`: JSON number 2dp (example shape) or null (§3).
- Dates `yyyy-MM-dd`; timestamps UTC `Z` (contract).

## 3. Metric definitions (pinned once, reused by T12/T16)

Additive sums over DailyCampaignMetric rows in range, org-scoped:

- spend = Σ(Spend × FxRate), revenue = Σ(ConversionValue × FxRate)
  — reporting currency via T6's stamped rate (direction pinned in
  T6: reporting units per 1 original). Original-currency sums are
  never mixed across accounts.
- impressions/clicks/conversions = plain sums.
- Derived from the **summed** values only (data-model rule;
  averaging daily ratios is forbidden):
  ctrPct = clicks/impressions×100; cpc = spend/clicks;
  cpm = spend/impressions×1000; cvrPct = conversions/clicks×100;
  cpa = spend/conversions; roas = revenue/spend.
- **Division by zero (decision 1):** denominator 0 → ratio is
  **null** *(recommended)*, not 0: 0 CPA and undefined CPA are
  different facts, and sorting/filtering must not conflate them.
  Alternative 0 matches some dashboards but lies in tables.
- **Previous period:** equal-length range immediately preceding
  `from` (example: Dec 1–7 vs Nov 24–30). `changePct` =
  (current − previous)/|previous|×100, 2dp; null when previous is
  0 or null (no infinity, no fake 0%). Ratio changePct compares
  the derived ratios, not the inputs.
- **Missing days (decision 2):** T6 stores absence, not zero rows.
  Trend/daily responses **zero-fill** every date in range for
  additive metrics *(recommended)* so charts don't gap, with
  ratios null on zero-denominator days; a `hasData` flag per point
  distinguishes "no rows" from "rows summing to zero" (paused
  campaign). Alternative: return only present dates and push
  gap-handling to every consumer (T9, T12) — rejected as
  definition drift. Totals are unaffected either way.
- Empty org / no accounts / no rows: 200 with zero totals, null
  ratios, null changePct, empty byChannel — not 404. Overview is
  a report, not a resource.
- Channels rows: one per channel that has at least one ad account
  (any status) in the org, zero-filled totals if no rows in range;
  overview `byChannel` mirrors this. Channel split sums to total
  (US-4) by construction: same query, grouped.
- Campaign table includes campaigns with no rows in range
  (zero totals, null ratios) when they match filters — a paused
  campaign must be findable (US-5 worst-performer hunt); status
  filter narrows. Daily drill-down zero-fills likewise.
- Freshness: `lastSyncUtc` = max LastSyncUtc over org accounts
  (null if never), `isStale` = null or older than 36h (NFR-7),
  `asOfUtc` = response generation time. These three are computed
  **outside** the cached payload (§5) so staleness never lags TTL.

## 4. Aggregation implementation (decision 6)

Options: (a) **raw SQL via `TenantScopedSql`** *(recommended)* —
project context already pins "Dapper for analytics reads", T3
built the helper with injected `@OrganizationId` + RLS backstop
for this task; aggregate SQL is explicit, reviewable, and the
query shape per endpoint is one grouped scan. (b) EF LINQ GroupBy
— tenant filter automatic and dialect-portable, but translation
of ratio/null-sort/paging shapes is opaque and it abandons the
T3 investment. (c) Hybrid EF for metadata + raw for sums — two
paths to keep consistent, rejected.

Design (a): `IAnalyticsStore` (Application) with Infrastructure
implementation issuing parameterised SQL through
`TenantScopedSql` only (raw-SQL scan allow-list unchanged).
Queries: overview = one grouped-by-channel scan over current +
previous ranges (single pass, CASE-split) joined to Campaign for
channel; trend = group by MetricDate (× channel); channels =
group by channel; campaigns = group by campaign with filters,
sort whitelist mapped to fixed SQL fragments (never string-built
from input), ROW_NUMBER paging; daily = campaign-scoped group by
date. All predicates: `OrganizationId = @OrganizationId` (helper
token) + date range; joins carry composite tenant keys.

Index: `IX_Metric_Org_Date (OrganizationId, MetricDate)` includes
Spend/Clicks/Impressions/Conversions/ConversionValue but **not
FxRate/CampaignId** — reporting sums and campaign grouping would
key-lookup. Additive migration extends the include list with
FxRate + CampaignId (drop/recreate index; no table shape change,
RLS untouched, offline script regenerated). Honest scale note:
at ~360 rows/account this is invisible; the index work is for
NFR-5's 5M-row design point, and no p95 claim is made from T7
tests (NFR-4 target stated, not measured).

SQLite-substitute honesty: SQLite SUM over EF-stored decimals
risks float affinity, so local tests do **not** assert aggregate
values through raw SQL on SQLite. Metric-definition math lives in
a pure Application calculator fed additive sums; golden-value
tests pin calculator + API behaviour with a fake store seeded
from T5's deterministic generator expectations. Real SQL
aggregation values are asserted in CI Testcontainers against SQL
Server (decimal exact), including totals-match-raw-sums (backlog
acceptance) computed independently in the test.

## 5. Redis cache (NFR-4, G2)

Cache-aside, aggregates only. `IAnalyticsCache` (Application);
Infrastructure Redis implementation via StackExchange.Redis
(already pinned; T0 health check precedent), fake in-memory
implementation for local tests.

- **Key:** `v1:analytics:{organizationId}:{generation}:{endpoint}:{sha256(canonical params)}`.
  Organization id is mandatory and first-class — a key without it
  is a forbidden shortcut (proposal). Canonical params = sorted,
  normalised (dates ISO, enums lowercased, defaults resolved
  *before* hashing so default and explicit-equal ranges share an
  entry). No user id: payload is org-shared and every
  `analytics.read` holder sees identical data (Viewer+), so no
  per-user data sits under a shared key. Reporting currency is
  implied by org; if org currency changes (PATCH, T10-era FR-5.4)
  generation invalidation covers it (§6).
- **Generation invalidation:** per-org counter key
  `v1:analytics:{organizationId}:gen`; invalidation increments it,
  orphaning all prior entries to TTL expiry. No KEYS/SCAN, no
  pattern delete (architecture §4 "Redis keys for that
  organization are invalidated" — generation is the mechanism).
- **TTL (decision 4):** 15 minutes *(recommended)* as backstop
  only; correctness comes from invalidation, TTL bounds damage
  from a missed invalidation path. Alternatives 60s (cache barely
  helps dashboard reloads) / 1h (stale window if invalidation
  breaks).
- **Invalidation triggers (§6):** sync success via
  `ISyncCompletionHook`; account connect/disconnect/purge;
  (future: org settings change). Sync *failure* does not
  invalidate — data didn't change.
- **Stampede:** per-instance keyed semaphore + double-checked
  cache read around compute; cross-instance duplicate compute is
  accepted at this scale (documented; distributed lock is the
  scale path, not v1 complexity).
- **Redis down (decision 3):** **fail open to database**
  *(recommended)* — log structured warning with correlation id,
  serve uncached, never 503 a read because the cache died
  (NFR-6: ingestion/cache failure never affects reads; readiness
  endpoint still reports Redis unhealthy separately, T0).
  Alternative fail-closed makes Redis a hard dependency of every
  dashboard read. Cache write failures likewise swallowed+logged.
  Short connect/command timeouts so fail-open is fast, not a hang.
- **Serialization:** the exact response DTO JSON (decimal strings
  preserved); version prefix in key allows shape evolution.
  Freshness fields (§3) are merged after cache retrieval, never
  cached.
- Local environment has no Redis: local tests use the fake;
  real-Redis behaviour (key isolation, generation invalidation,
  TTL, fail-open against a stopped container) is CI Testcontainers
  only, labelled as such.

## 6. Invalidation wiring

T6's `ISyncCompletionHook.OnSyncSucceededAsync(org, account, run)`
no-op is replaced by a cache-invalidation implementation,
registered in **both** Api and Worker (sync executes in Worker;
manual queueing is Api). Hook failure must not fail the sync —
the run already committed; log + rely on TTL, and the failure is
visible in logs (acceptance "cache invalidated after sync" is
tested on the success path, not by coupling sync success to Redis
health). Connect/disconnect/purge use cases call the same
invalidation service after their transaction commits (account set
changes byChannel/channels rows even before first sync).

## 7. Permissions and isolation

New `analytics.read` granted to Viewer, Analyst, Admin, Owner
(catalogue V; FR-4 has no role restriction). Matrix tests gain
rows; ungated-endpoint scan covers all five actions; controllers
declare permission, never role (T4 rule). No-org token → 403
`tenant.forbidden`. Campaign daily for another tenant's campaign
→ identical 404 to nonexistent (existence check under tenant
filter/RLS, T3 pattern). Cache isolation is tested as a security
property: org A's cached overview must be unreachable from org B
even with identical parameters (key contains org; fake-cache and
CI Redis tests both pin it).

## 8. Test plan (honest split)

Local (SQLite substitute + fake cache; proves logic, not RLS/Redis):
- Metric calculator golden values from T5 generator expectations:
  FX-converted spend/revenue, every ratio, div-zero nulls,
  previous-period changePct incl. null cases, zero-fill +
  hasData, channel-split sums to total (US-4).
- API matrix: Viewer+ 200, no-org 403, unauthenticated 401,
  validation bounds (366d, bad metric/groupBy/sort/channel,
  page/pageSize caps), campaign sort/filter/search/paging incl.
  nulls-last and US-5 Meta-by-CPA-desc, cross-tenant daily 404,
  empty-org zeros.
- Cache: key contains org + generation (asserted structurally),
  canonical-param equivalence, hit avoids store (counting fake
  store), invalidation on hook/connect/disconnect, TTL expiry
  via fake clock, stampede single-compute under parallel calls,
  Redis-down fail-open via throwing fake.
- BDD: US-4 overview/trend-split/stale and US-5 sort/filter/
  drill-down scenarios on the substitute, labelled.

CI-only (Testcontainers SQL Server + Redis; written, skip locally):
- Raw aggregation SQL under RLS: totals match independent raw sums
  (backlog acceptance), cross-tenant rows invisible even with
  cache warm for the other org, TenantScopedSql real execution
  per endpoint query.
- Real Redis: generation invalidation orphans entries, TTL,
  fail-open with Redis container stopped, key isolation between
  orgs on a shared Redis.
- Index migration applies on T1+T4+T6 schema; query uses
  IX_Metric_Org_Date (plan check best-effort, not a perf claim).

## 9. Scope out

Frontend dashboard/trend/table UI (T8/T9); anomaly detection
(T10); MCP tools (T12 — reuses §3 definitions); CSV export
FR-4.5 (deferred, proposal); budget recommendations (T16);
week/month granularity; account-level filter on overview;
distributed cache lock; archiving T4–T6.

## 10. Decisions (RESOLVED 2026-12-20, user approved all
recommendations)

1. **Division by zero:** ratio null *(recommended)* vs 0.
   Null is truthful and sorts last; 0 matches some dashboards
   but conflates undefined with zero performance.
2. **Missing days:** zero-fill + hasData flag *(recommended)*
   vs gaps-only-present-dates. Zero-fill gives T9/T12 one shape.
3. **Redis down:** fail open to DB *(recommended, NFR-6)* vs
   fail closed 503. Fail-open keeps reads alive; readiness
   still surfaces the outage.
4. **TTL:** 15 min backstop *(recommended)* vs 60s vs 1h.
   Invalidation is the correctness mechanism; TTL bounds misses.
5. **Default range:** last 30 days ending yesterday UTC
   *(recommended; dashboard convention, inside 60-day seed
   history)* vs last 7 days (US-4 wording) vs require explicit
   from/to (400). US-4's 7 days is a scenario, not a default spec.
6. **Aggregation:** raw SQL via TenantScopedSql *(recommended)*
   vs EF LINQ GroupBy. Raw matches project context + T3 helper;
   EF is dialect-portable but opaque for these shapes.

## Bugfix note (2026-12-21): cache cancellation contract

CI 50793379846: sync succeeded 6/6 and anomalies were created,
yet all 15 analytics requests returned 500
`TaskCanceledException` at the Redis connect gate
(`_connectGate.WaitAsync(ct)`, caller request token, outside the
fail-open try; cancellation also excluded from the service-level
catches). Decision 3 (fail open) is now enforced structurally:
connect is a lock-based single-flight task with its own bounded
timeout and reconnect cooldown, cache internals never observe the
caller token, and every cache operation catches all exceptions
and fails open. AnalyticsService TryGet/TrySet likewise swallow
cache cancellation; genuine caller cancellation surfaces in the
compute/store path. Proven: exception site and catch-filter gaps
in code + CI log. Inferred: exact interleaving (frontend
abort/remount vs gate holder) that canceled each waiter.
