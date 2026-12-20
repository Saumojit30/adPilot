# T7 — Analytics API with Redis cache

Status: IMPLEMENTED 2026-12-20 under user approval of all six
recommended decisions in design.md §10 (div-zero ratio null;
zero-fill + hasData; Redis fail-open; 15-min TTL backstop +
generation invalidation; default last 30 days ending yesterday
UTC; raw SQL via TenantScopedSql). CSV export FR-4.5 deferred as
recorded. Not archived: archive after CI verification + user
review, as with T4–T6. Backlog task T7 in
`docs/task-backlog.md` (depends on T6; FR-4.1 to FR-4.4; done when
"Totals match raw sums; cache invalidated after sync"). T0–T3
done/archived/CI-verified; T4+T5 implemented, pushed (`96617da`),
CI run 50648709822 SUCCESS, unarchived pending user review; T6
implemented locally (`22d6a4b`, `f74562c`), unpushed/unarchived.
T7 is designed on T6's canonical metrics. Archiving T4–T6 is out
of scope here. One change per task (user instruction 2026-12-20).

## Why

T6 lands trustworthy canonical rows, but nothing reads them back:
there is no overview, no trend, no campaign table — the dashboard
(T9), MCP tools (T12) and budget recommendations (T16) all need
the same aggregates, computed the same way, or every consumer
invents its own definition of ROAS. T7 pins the metric definitions
once, serves them through the catalogue's analytics endpoints, and
adds the Redis aggregate cache (NFR-4) with explicit invalidation
after sync (architecture §4). It is also the first task where the
cache itself is a tenant-isolation surface (PRD G2: "strict tenant
isolation at every layer: API, database, **cache**, MCP tools") —
a cache key without the organization id is a cross-tenant data
leak that bypasses both T3 barriers, so key design is treated as
a security decision, not a performance detail.

## What changes

Per `docs/task-backlog.md` T7, `docs/prd.md` FR-4.1–FR-4.4,
US-4/US-5, NFR-4/NFR-7, `docs/api-contract.md` Analytics (M4)
catalogue + overview example, `docs/data-model.md`
(DailyCampaignMetric, IX_Metric_Org_Date, ratios computed at query
time), `docs/architecture.md` §3/§4 (Dapper analytics reads, Redis
invalidation after sync):

- **Five endpoints** (catalogue role V = Viewer+): overview KPIs
  with previous-period change (FR-4.1), daily trend optionally
  split by channel (FR-4.2), channel breakdown (FR-4.3), paged
  sortable/filterable campaign table (FR-4.3), campaign daily
  drill-down (FR-4.4). New `analytics.read` permission, Viewer+.
- **Metric definitions pinned once** (design §3): reporting-currency
  spend/revenue via the per-row stamped `FxRate`
  (reporting = original × rate, T6), additive sums only, ratios
  (CTR/CPC/CPM/CVR/CPA/ROAS) derived at read time from summed
  values — never averaged, never stored (data-model rule).
  Division-by-zero, previous-period and missing-day semantics
  decided explicitly, not left to whichever query runs first.
- **Aggregation via `TenantScopedSql`** (T3 decision 2 built the
  helper for exactly this; project context: "Dapper for analytics
  reads"): every query carries the injected `@OrganizationId`
  predicate and runs over the EF connection so RLS backstops it.
  One additive index migration: `IX_Metric_Org_Date` currently
  includes Spend/Clicks/Impressions/Conversions/ConversionValue
  but **not FxRate or CampaignId**, so reporting-currency sums
  would key-lookup every row; the include list is extended.
- **Redis cache-aside for aggregates only**: key includes
  organization id + endpoint + canonical parameter hash +
  per-org generation; invalidation by generation increment via
  T6's `ISyncCompletionHook` on sync success and on account
  connect/disconnect/purge; TTL as backstop; stampede guard;
  Redis-down behaviour decided in §10. No raw rows, no per-user
  data under a shared key.
- **Freshness metadata** on overview: `lastSyncUtc` (last success,
  T6 semantics), `isStale` at >36h (NFR-7/US-4), `asOfUtc`.
- **CSV export (FR-4.5) explicitly deferred**: it is in the
  api-contract catalogue but priority **C** and outside T7's
  FR-4.1–FR-4.4 backlog scope; flagged here so the catalogue gap
  is a recorded decision, not an oversight. It lands with/after
  the T9 table view it exports.

## Impact

- New Application analytics use cases + metric-definition module;
  Infrastructure analytics store (TenantScopedSql), Redis cache
  implementation (StackExchange.Redis already pinned, used by the
  T0 health check), sync-hook implementation replacing the T6
  no-op; Api analytics controller.
- Permission matrix gains `analytics.read` (Viewer/Analyst/Admin/
  Owner); ungated-endpoint scan covers the new actions.
- Additive migration only (index include extension); no schema
  shape change, RLS predicates unchanged.
- Worker registers the cache invalidation hook (sync runs there);
  Api registers cache read/write. Redis connection string already
  in Compose for both hosts.
- No frontend (T8/T9), no anomaly detection (T10), no MCP tools
  (T12 reuses these definitions), no export, no archiving T4–T6.

## Forbidden shortcuts

No cache key without organization id. No float/double money or
ratios anywhere in the pipeline (decimal end to end; JSON decimal
strings per api-contract). No stored ratios, no averaged ratios.
No tenant from client (path/query/body/header). No caching raw
metric rows or per-user payloads under an org-shared key. No
silent zero for undefined ratios unless decision 1 says so. No
KEYS/SCAN-based invalidation. No fake performance claims: the
dataset is ~360 rows/account; NFR-4's p95 target is designed for,
not measured, in T7.
