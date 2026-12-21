# T7 tasks — analytics API + Redis cache

## 1. Metric definitions + permission

- [x] 1.1 `analytics.read` permission (Viewer+) in matrix + tests;
      ungated-endpoint scan covers the five analytics actions
- [x] 1.2 Pure metric calculator (Application): additive sums →
      spend/revenue via stamped FxRate, ratios from sums,
      div-zero semantics (decision 1), previous-period changePct,
      zero-fill + hasData (decision 2); golden-value unit tests
      from T5 generator expectations
- [x] 1.3 DTOs + decimal-string formatting (design §2); correct
      api-contract money-convention row to match example shape

## 2. Aggregation store

- [x] 2.1 `IAnalyticsStore` + TenantScopedSql implementation:
      overview (current+previous, by channel), trend, channels,
      campaigns (filters/sort whitelist/ROW_NUMBER paging),
      campaign daily; sort fragments fixed, never input-built
- [x] 2.2 Additive migration: IX_Metric_Org_Date include +=
      FxRate, CampaignId; offline SQL script regenerated;
      RLS predicates unchanged (14 FILTER + 28 BLOCK)
- [x] 2.3 Store contract tests with fake store for API layer;
      SQL-shape tests (org token present, parameters bound)

## 3. Endpoints

- [x] 3.1 Overview + channels (FR-4.1/4.3) incl. freshness
      fields outside cached payload, isStale >36h (NFR-7)
- [x] 3.2 Trend (FR-4.2): metric/groupBy whitelists, channel
      split sums to total per day (US-4)
- [x] 3.3 Campaign table (FR-4.3): channel/status/search filters,
      sort incl. nulls-last + id tie-break, paged envelope (US-5)
- [x] 3.4 Campaign daily (FR-4.4): header + zero-filled days,
      cross-tenant identical 404
- [x] 3.5 Parameter validation: both-or-neither dates, ≤366d,
      default range (decision 5), page/pageSize caps, 400
      problem-details with field errors; empty-org zeros

## 4. Redis cache

- [x] 4.1 `IAnalyticsCache` + Redis implementation: org+generation
      key design, canonical-param hash, TTL (decision 4),
      short timeouts, fail-open (decision 3) with structured log
- [x] 4.2 Cache-aside wiring per endpoint; stampede keyed
      semaphore + double-check; aggregates only, DTO JSON
- [x] 4.3 Invalidation service: generation increment; replace
      T6 no-op `ISyncCompletionHook`; register Api + Worker;
      hook failure logs, never fails sync
- [x] 4.4 Invalidate on account connect/disconnect/purge after
      commit; sync failure does not invalidate
- [x] 4.5 Fake cache + tests: key isolation between orgs,
      canonical equivalence, hit avoids store, invalidation,
      TTL fake-clock expiry, stampede single-compute, fail-open

## 5. BDD + docs

- [x] 5.1 Reqnroll US-4 (overview change, trend split sums,
      stale banner data) + US-5 (sort CPA desc + Meta filter,
      drill-down) on SQLite substitute, labelled
- [x] 5.2 README roadmap/status/verification; api-contract
      analytics semantics section (defaults, null ratios,
      zero-fill, export deferred FR-4.5)

## 6. CI-only verification (written here, run in CI)

- [x] 6.1 (written; CI-only, skipped locally DockerUnavailable) Testcontainers SQL Server: totals match independent raw
      sums, aggregation under RLS + cross-tenant invisibility
      with warm cache, index migration on T1+T4+T6 schema
- [x] 6.2 (written; CI-only, skipped locally DockerUnavailable) Testcontainers Redis: generation invalidation, TTL,
      org key isolation on shared Redis, fail-open with Redis
      stopped; compose smoke with cache enabled

## 7. Close-out

- [x] 7.1 Build 0/0, exact test counts, validate --all, live
      smoke (health, unauthenticated analytics 401, no-org 403)
- [x] 7.2 Record decisions/task status/verification in change
      docs; commit; do not archive (after CI + user review)

## Verification record (2026-12-20, local)

- Build 0 warnings / 0 errors (warnings-as-errors).
- UnitTests 304/304 (256 prior + 44 analytics + 4 permission-matrix
  cells); Specs (Reqnroll) 23/23 (5 new US-4/US-5 scenarios, fake
  store/cache on SQLite substitute, labelled).
- IntegrationTests 1 passed + 44 skipped (DockerUnavailable);
  4 new T7 Testcontainers tests written (SQL totals vs raw sums,
  index include shape, real-Redis invalidation/isolation/TTL/
  fail-open, cross-tenant warm-cache invisibility).
- openspec validate --all: 8 passed, 0 failed (2 pre-existing
  tenant-context long-requirement warnings).
- Live smoke: /health/live 200, /health/ready 503 naming
  sqlserver+redis, unauthenticated analytics 401 problem details;
  no-org 403 covered by API tests. Server stopped, port free.
- Migration 20261220174522_T7AnalyticsIndex (index include +=
  FxRate, CampaignId); offline script regenerated (817 lines,
  14 FILTER + 28 BLOCK predicates unchanged).
- Archive deliberately left open until CI green + user review.

## 8. Bugfix — cache cancellation 500s (2026-12-21, CI 50793379846)

- [x] 8.1 Root cause: `RedisAnalyticsCache.DatabaseAsync` waited on
      the connect semaphore with the caller's request token,
      outside the fail-open try; `TaskCanceledException` was also
      excluded from `IsRedisFailure` and from AnalyticsService
      TryGet/TrySet catches. Concurrent dashboard requests aborted
      by the frontend surfaced as analytics 500s (15/15 in CI),
      violating decision 3 fail-open.
- [x] 8.2 Fix: lock-based single-flight connect task with own
      bounded timeout, immune to waiter cancellation; 5s
      reconnect cooldown; cache internals never observe the caller
      token; Get/Set/Invalidate catch all exceptions and fail
      open; TryGet/TrySet swallow cache cancellation too (genuine
      caller cancellation surfaces in compute/store).
- [x] 8.3 Regression tests: cache-internal TaskCanceledException
      fails open to store; 12 concurrent pre-canceled callers
      against unreachable Redis all miss, none throw;
      unconfigured Redis misses. UnitTests 349/349.
- [ ] 8.4 CI green on compose (dashboard KPIs non-zero) — archive
      stays blocked on it.

## 9. Bugfix — compute decoupled from client disconnect (2026-12-21, CI 50805278599)

- [x] 9.1 Root cause: cache fix landed, but browser abort/remount
      still canceled the request token during SQL compute
      (analytics 500 TaskCanceled in EF open, nginx 499); cache
      never filled, every reload repeated the canceled compute.
- [x] 9.2 Fix: CachedAsync stampede-gate wait uses
      CancellationToken.None (holder compute is bounded),
      compute delegate receives its own 30s bounded token, cache
      set uses None; campaign-daily path same. First load fills
      cache even if the browser disconnects; next load hits it.
- [x] 9.3 ProblemDetails middleware: OperationCanceledException
      with RequestAborted canceled => 499, no error log/body;
      internal cancellation without client abort stays 500.
- [x] 9.4 Regression tests: caller cancels mid-compute, compute
      token unaffected, cache filled, second call cached;
      middleware 499 vs 500. Playwright KPI poll waits for
      networkidle settle before reload cycles (T9 §9).
- [ ] 9.5 CI green on compose (dashboard KPIs non-zero) — with 8.4.
