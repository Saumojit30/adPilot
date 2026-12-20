# T7 tasks — analytics API + Redis cache

## 1. Metric definitions + permission

- [ ] 1.1 `analytics.read` permission (Viewer+) in matrix + tests;
      ungated-endpoint scan covers the five analytics actions
- [ ] 1.2 Pure metric calculator (Application): additive sums →
      spend/revenue via stamped FxRate, ratios from sums,
      div-zero semantics (decision 1), previous-period changePct,
      zero-fill + hasData (decision 2); golden-value unit tests
      from T5 generator expectations
- [ ] 1.3 DTOs + decimal-string formatting (design §2); correct
      api-contract money-convention row to match example shape

## 2. Aggregation store

- [ ] 2.1 `IAnalyticsStore` + TenantScopedSql implementation:
      overview (current+previous, by channel), trend, channels,
      campaigns (filters/sort whitelist/ROW_NUMBER paging),
      campaign daily; sort fragments fixed, never input-built
- [ ] 2.2 Additive migration: IX_Metric_Org_Date include +=
      FxRate, CampaignId; offline SQL script regenerated;
      RLS predicates unchanged (14 FILTER + 28 BLOCK)
- [ ] 2.3 Store contract tests with fake store for API layer;
      SQL-shape tests (org token present, parameters bound)

## 3. Endpoints

- [ ] 3.1 Overview + channels (FR-4.1/4.3) incl. freshness
      fields outside cached payload, isStale >36h (NFR-7)
- [ ] 3.2 Trend (FR-4.2): metric/groupBy whitelists, channel
      split sums to total per day (US-4)
- [ ] 3.3 Campaign table (FR-4.3): channel/status/search filters,
      sort incl. nulls-last + id tie-break, paged envelope (US-5)
- [ ] 3.4 Campaign daily (FR-4.4): header + zero-filled days,
      cross-tenant identical 404
- [ ] 3.5 Parameter validation: both-or-neither dates, ≤366d,
      default range (decision 5), page/pageSize caps, 400
      problem-details with field errors; empty-org zeros

## 4. Redis cache

- [ ] 4.1 `IAnalyticsCache` + Redis implementation: org+generation
      key design, canonical-param hash, TTL (decision 4),
      short timeouts, fail-open (decision 3) with structured log
- [ ] 4.2 Cache-aside wiring per endpoint; stampede keyed
      semaphore + double-check; aggregates only, DTO JSON
- [ ] 4.3 Invalidation service: generation increment; replace
      T6 no-op `ISyncCompletionHook`; register Api + Worker;
      hook failure logs, never fails sync
- [ ] 4.4 Invalidate on account connect/disconnect/purge after
      commit; sync failure does not invalidate
- [ ] 4.5 Fake cache + tests: key isolation between orgs,
      canonical equivalence, hit avoids store, invalidation,
      TTL fake-clock expiry, stampede single-compute, fail-open

## 5. BDD + docs

- [ ] 5.1 Reqnroll US-4 (overview change, trend split sums,
      stale banner data) + US-5 (sort CPA desc + Meta filter,
      drill-down) on SQLite substitute, labelled
- [ ] 5.2 README roadmap/status/verification; api-contract
      analytics semantics section (defaults, null ratios,
      zero-fill, export deferred FR-4.5)

## 6. CI-only verification (written here, run in CI)

- [ ] 6.1 Testcontainers SQL Server: totals match independent raw
      sums, aggregation under RLS + cross-tenant invisibility
      with warm cache, index migration on T1+T4+T6 schema
- [ ] 6.2 Testcontainers Redis: generation invalidation, TTL,
      org key isolation on shared Redis, fail-open with Redis
      stopped; compose smoke with cache enabled

## 7. Close-out

- [ ] 7.1 Build 0/0, exact test counts, validate --all, live
      smoke (health, unauthenticated analytics 401, no-org 403)
- [ ] 7.2 Record decisions/task status/verification in change
      docs; commit; do not archive (after CI + user review)
