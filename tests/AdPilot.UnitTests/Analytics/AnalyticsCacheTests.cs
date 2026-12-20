using AdPilot.Application.Analytics;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdPilot.UnitTests.Analytics;

/// <summary>
/// T7 cache behaviour (design §5, G2): org-scoped keys, generation
/// invalidation, canonical-param equivalence, TTL backstop,
/// stampede single-compute, fail-open. Fake cache/store/clock —
/// real Redis behaviour is CI Testcontainers (task 6.2).
/// </summary>
public sealed class AnalyticsCacheTests
{
    private static readonly Guid OrgA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OrgB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateRange Range =
        new(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 7));

    private sealed class Harness
    {
        public FakeClock Clock { get; } = new(
            new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        public FakeAnalyticsStore Store { get; } = new();
        public FakeAnalyticsCache Cache { get; }
        public AmbientTenantContext Tenant { get; } = new();
        public AnalyticsStampedeGuard Guard { get; } = new();

        public Harness()
        {
            Cache = new FakeAnalyticsCache(Clock);
            Store.AccountChannels.Add(Channel.Google);
            Store.Rows.Add((
                new DateOnly(2026, 12, 3), Channel.Google,
                new AdditiveTotals(1000m, 10000, 250, 25m, 3500m)));
        }

        public AnalyticsService Service() => new(
            Tenant, Store, Cache, Guard, Clock,
            NullLogger<AnalyticsService>.Instance);
    }

    [Fact]
    public void Cache_key_contains_organization_and_generation()
    {
        var key = AnalyticsCacheKey.Build(OrgA, 3, "overview", "from=x&to=y");
        Assert.StartsWith($"v1:analytics:{OrgA:D}:3:overview:", key);
        Assert.Equal(
            $"v1:analytics:{OrgA:D}:gen",
            AnalyticsCacheKey.GenerationKey(OrgA));
        // Same params, different org: different key — no shared entry.
        Assert.NotEqual(
            key, AnalyticsCacheKey.Build(OrgB, 3, "overview", "from=x&to=y"));
    }

    [Fact]
    public async Task Hit_avoids_store_and_invalidation_forces_recompute()
    {
        var h = new Harness();
        using var scope = h.Tenant.BeginOrganization(OrgA);
        var service = h.Service();

        var first = await service.GetOverviewAsync(Range, CancellationToken.None);
        Assert.Equal("1000.00", first.Totals.Spend.Value?.ToString());
        Assert.Equal(1, h.Store.OverviewCalls);

        var second = await service.GetOverviewAsync(Range, CancellationToken.None);
        Assert.Equal("1000.00", second.Totals.Spend.Value?.ToString());
        Assert.Equal(1, h.Store.OverviewCalls); // served from cache

        // New data + invalidation (sync success path): recompute.
        h.Store.Rows.Add((
            new DateOnly(2026, 12, 4), Channel.Google,
            new AdditiveTotals(500m, 5000, 100, 10m, 1500m)));
        await h.Cache.InvalidateAsync(OrgA, CancellationToken.None);
        var third = await service.GetOverviewAsync(Range, CancellationToken.None);
        Assert.Equal("1500.00", third.Totals.Spend.Value?.ToString());
        Assert.Equal(2, h.Store.OverviewCalls);
    }

    [Fact]
    public async Task Org_b_never_receives_org_a_cached_totals()
    {
        var h = new Harness();
        using (h.Tenant.BeginOrganization(OrgA))
        {
            var a = await h.Service().GetOverviewAsync(Range, CancellationToken.None);
            Assert.Equal("1000.00", a.Totals.Spend.Value?.ToString());
        }

        // Org B has no rows in the fake store view for its scope; the
        // store is shared here, so prove isolation at the cache layer:
        // B's identical request must miss A's entry and recompute.
        var callsBefore = h.Store.OverviewCalls;
        using (h.Tenant.BeginOrganization(OrgB))
        {
            await h.Service().GetOverviewAsync(Range, CancellationToken.None);
        }

        Assert.Equal(callsBefore + 1, h.Store.OverviewCalls);
        Assert.Contains(h.Cache.Keys, k => k.Contains(OrgA.ToString("D")));
        Assert.Contains(h.Cache.Keys, k => k.Contains(OrgB.ToString("D")));
    }

    [Fact]
    public async Task Default_and_explicit_equal_ranges_share_entry()
    {
        var h = new Harness();
        using var scope = h.Tenant.BeginOrganization(OrgA);
        var errors = new Dictionary<string, string[]>();
        Assert.True(AnalyticsQueryParsing.TryParseRange(
            null, null, h.Clock, out var defaultRange, errors));
        // Clock is 2026-12-20: default = 2026-11-20..2026-12-19.
        var explicitRange = new DateRange(
            new DateOnly(2026, 11, 20), new DateOnly(2026, 12, 19));
        Assert.Equal(explicitRange, defaultRange);

        await h.Service().GetOverviewAsync(defaultRange, CancellationToken.None);
        await h.Service().GetOverviewAsync(explicitRange, CancellationToken.None);
        Assert.Equal(1, h.Store.OverviewCalls);
    }

    [Fact]
    public async Task Ttl_expiry_forces_recompute()
    {
        var h = new Harness();
        using var scope = h.Tenant.BeginOrganization(OrgA);
        await h.Service().GetOverviewAsync(Range, CancellationToken.None);
        h.Clock.Advance(TimeSpan.FromMinutes(16)); // past 15-min TTL
        await h.Service().GetOverviewAsync(Range, CancellationToken.None);
        Assert.Equal(2, h.Store.OverviewCalls);
    }

    [Fact]
    public async Task Cache_failure_fails_open_to_store()
    {
        var h = new Harness();
        h.Cache.ThrowOnAccess = true;
        using var scope = h.Tenant.BeginOrganization(OrgA);
        var overview = await h.Service().GetOverviewAsync(
            Range, CancellationToken.None);
        Assert.Equal("1000.00", overview.Totals.Spend.Value?.ToString());
        Assert.Equal(1, h.Store.OverviewCalls);
    }

    [Fact]
    public async Task Stampede_computes_once_under_parallel_calls()
    {
        var h = new Harness();
        var service = h.Service();
        // Parallel flows each need their own ambient scope.
        var tasks = Enumerable.Range(0, 16).Select(async _ =>
        {
            using var scope = h.Tenant.BeginOrganization(OrgA);
            return await service.GetOverviewAsync(Range, CancellationToken.None);
        });
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal("1000.00", r.Totals.Spend.Value?.ToString()));
        Assert.Equal(1, h.Store.OverviewCalls);
    }

    [Fact]
    public async Task Freshness_never_served_from_cache()
    {
        var h = new Harness();
        h.Store.OrgInfo = new OrgAnalyticsInfo(
            "INR", new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc));
        using var scope = h.Tenant.BeginOrganization(OrgA);
        var fresh = await h.Service().GetOverviewAsync(Range, CancellationToken.None);
        Assert.False(fresh.IsStale);
        Assert.Equal("2026-12-20T11:00:00Z", fresh.LastSyncUtc);

        // 40h later the aggregate is still cached (TTL aside, force
        // expiry) but staleness must reflect the new clock.
        h.Clock.Advance(TimeSpan.FromHours(40));
        var stale = await h.Service().GetOverviewAsync(Range, CancellationToken.None);
        Assert.True(stale.IsStale);
    }

    [Fact]
    public async Task Trend_channel_split_sums_to_total_per_day()
    {
        var h = new Harness();
        h.Store.AccountChannels.Add(Channel.Meta);
        h.Store.Rows.Add((
            new DateOnly(2026, 12, 3), Channel.Meta,
            new AdditiveTotals(400m, 8000, 160, 16m, 1200m)));
        using var scope = h.Tenant.BeginOrganization(OrgA);

        var total = await h.Service().GetTrendAsync(
            Range, AnalyticsMetric.Spend, groupByChannel: false,
            CancellationToken.None);
        var split = await h.Service().GetTrendAsync(
            Range, AnalyticsMetric.Spend, groupByChannel: true,
            CancellationToken.None);

        Assert.Equal(7, total.Points!.Count); // zero-filled
        var day = total.Points.Single(p => p.Date == "2026-12-03");
        Assert.Equal("1400.00", day.Value);
        Assert.True(day.HasData);
        var missing = total.Points.Single(p => p.Date == "2026-12-01");
        Assert.Equal("0.00", missing.Value);
        Assert.False(missing.HasData);

        foreach (var point in total.Points)
        {
            var channelSum = split.Series!
                .Select(s => s.Points.Single(p => p.Date == point.Date))
                .Sum(p => decimal.Parse((string)p.Value!));
            Assert.Equal(decimal.Parse((string)point.Value!), channelSum);
        }
    }
}
