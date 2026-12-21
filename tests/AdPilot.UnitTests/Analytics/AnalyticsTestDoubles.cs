using AdPilot.Application.Analytics;
using AdPilot.Domain;

namespace AdPilot.UnitTests.Analytics;

/// <summary>
/// In-memory IAnalyticsStore seeded with additive rows (design §4
/// honesty rule: local tests pin calculator + API behaviour with a
/// fake store; real SQL aggregation values are CI-asserted).
/// Campaign filtering/sorting/paging mirrors the SQL store using the
/// shared MetricCalculator sort semantics.
/// </summary>
public sealed class FakeAnalyticsStore : IAnalyticsStore
{
    public OrgAnalyticsInfo OrgInfo { get; set; } = new("INR", null);
    public List<Channel> AccountChannels { get; } = [];
    public List<(DateOnly Date, Channel Channel, AdditiveTotals Totals)> Rows { get; } = [];
    public List<CampaignStoreRow> Campaigns { get; } = [];
    public Dictionary<Guid, List<DailyStoreRow>> CampaignDays { get; } = [];
    public int OverviewCalls { get; private set; }

    /// <summary>Optional hook inside overview compute (cancellation tests).</summary>
    public Func<CancellationToken, Task>? OnOverviewCompute { get; set; }
    public int TrendCalls { get; private set; }

    public Task<OrgAnalyticsInfo> GetOrgInfoAsync(CancellationToken ct) =>
        Task.FromResult(OrgInfo);

    public async Task<OverviewStoreData> GetOverviewAsync(
        DateRange range, DateRange previous, CancellationToken ct)
    {
        OverviewCalls++;
        if (OnOverviewCompute is not null)
        {
            await OnOverviewCompute(ct);
        }

        return new OverviewStoreData(
            AccountChannels.ToList(),
            GroupByChannel(range), GroupByChannel(previous));
    }

    public Task<IReadOnlyList<TrendStoreRow>> GetTrendAsync(
        DateRange range, bool groupByChannel, CancellationToken ct)
    {
        TrendCalls++;
        var inRange = Rows.Where(r => r.Date >= range.From && r.Date <= range.To);
        IReadOnlyList<TrendStoreRow> result = groupByChannel
            ? inRange
                .GroupBy(r => (r.Date, r.Channel))
                .Select(g => new TrendStoreRow(
                    g.Key.Date, g.Key.Channel,
                    g.Aggregate(AdditiveTotals.Zero, (a, r) => a.Plus(r.Totals))))
                .ToList()
            : inRange
                .GroupBy(r => r.Date)
                .Select(g => new TrendStoreRow(
                    g.Key, null,
                    g.Aggregate(AdditiveTotals.Zero, (a, r) => a.Plus(r.Totals))))
                .ToList();
        return Task.FromResult(result);
    }

    public Task<IReadOnlyList<ChannelTotalsRow>> GetChannelsAsync(
        DateRange range, CancellationToken ct)
    {
        var grouped = GroupByChannel(range).ToDictionary(r => r.Channel);
        IReadOnlyList<ChannelTotalsRow> result = AccountChannels
            .Distinct()
            .Select(channel => grouped.TryGetValue(channel, out var row)
                ? row
                : new ChannelTotalsRow(channel, AdditiveTotals.Zero, false))
            .ToList();
        return Task.FromResult(result);
    }

    public Task<CampaignStorePage> GetCampaignsAsync(
        CampaignQuery query, CancellationToken ct)
    {
        var filtered = Campaigns.Where(c =>
            (query.Channel is null || c.Channel == query.Channel)
            && (query.Status is null || c.Status == query.Status)
            && (query.Search is null
                || c.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase)));
        var sorted = MetricCalculator.SortCampaigns(
            filtered, query.SortField, query.Descending);
        var page = sorted
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .ToList();
        return Task.FromResult(new CampaignStorePage(page, sorted.Count));
    }

    public Task<CampaignDailyStoreData?> GetCampaignDailyAsync(
        Guid campaignId, DateRange range, CancellationToken ct)
    {
        var campaign = Campaigns.FirstOrDefault(c => c.Id == campaignId);
        if (campaign is null)
        {
            return Task.FromResult<CampaignDailyStoreData?>(null);
        }

        var header = new CampaignHeaderDto(
            campaign.Id, campaign.Name,
            campaign.Channel.ToString().ToLowerInvariant(),
            campaign.Status.ToString(),
            campaign.AdAccountId, campaign.AdAccountName);
        var days = CampaignDays.TryGetValue(campaignId, out var rows)
            ? rows.Where(d => d.Date >= range.From && d.Date <= range.To).ToList()
            : [];
        return Task.FromResult<CampaignDailyStoreData?>(
            new CampaignDailyStoreData(header, days));
    }

    private List<ChannelTotalsRow> GroupByChannel(DateRange range) =>
        Rows.Where(r => r.Date >= range.From && r.Date <= range.To)
            .GroupBy(r => r.Channel)
            .Select(g => new ChannelTotalsRow(
                g.Key,
                g.Aggregate(AdditiveTotals.Zero, (a, r) => a.Plus(r.Totals)),
                true))
            .ToList();
}

/// <summary>
/// In-memory cache with the same key/generation semantics as Redis
/// (design §5), fake-clock TTL, and a switchable failure mode for
/// fail-open tests. Keys are exposed so tests can assert the org id
/// is structurally present.
/// </summary>
public sealed class FakeAnalyticsCache(TimeProvider clock)
    : IAnalyticsCache, IAnalyticsCacheInvalidator
{
    private readonly Dictionary<string, (string Value, DateTimeOffset Expires)> _entries = [];
    private readonly Dictionary<Guid, long> _generations = [];
    private readonly TimeSpan _ttl = TimeSpan.FromMinutes(15);

    public bool ThrowOnAccess { get; set; }
    public bool ThrowCancellationOnAccess { get; set; }
    public int Invalidations { get; private set; }
    public IReadOnlyCollection<string> Keys => _entries.Keys.ToList();

    public Task<AnalyticsCacheEntry> GetAsync(
        Guid organizationId, string endpoint, string canonicalParams,
        CancellationToken ct)
    {
        ThrowIfConfigured();
        var generation = Generation(organizationId);
        var key = AnalyticsCacheKey.Build(
            organizationId, generation, endpoint, canonicalParams);
        if (_entries.TryGetValue(key, out var entry)
            && entry.Expires > clock.GetUtcNow())
        {
            return Task.FromResult(new AnalyticsCacheEntry(entry.Value, generation));
        }

        return Task.FromResult(new AnalyticsCacheEntry(null, generation));
    }

    public Task SetAsync(
        Guid organizationId, long generation, string endpoint,
        string canonicalParams, string value, CancellationToken ct)
    {
        ThrowIfConfigured();
        var key = AnalyticsCacheKey.Build(
            organizationId, generation, endpoint, canonicalParams);
        _entries[key] = (value, clock.GetUtcNow() + _ttl);
        return Task.CompletedTask;
    }

    public Task InvalidateAsync(Guid organizationId, CancellationToken ct)
    {
        ThrowIfConfigured();
        Invalidations++;
        _generations[organizationId] = Generation(organizationId) + 1;
        return Task.CompletedTask;
    }

    private long Generation(Guid organizationId) =>
        _generations.TryGetValue(organizationId, out var generation)
            ? generation
            : 0;

    private void ThrowIfConfigured()
    {
        if (ThrowCancellationOnAccess)
        {
            // Cache-internal cancellation (CI 50793379846): must
            // fail open, never surface as a 500.
            throw new TaskCanceledException("cache connect canceled (test double)");
        }

        if (ThrowOnAccess)
        {
            throw new InvalidOperationException("cache is down (test double)");
        }
    }
}

/// <summary>Manually advanced clock for TTL/staleness/default-range tests.</summary>
public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
