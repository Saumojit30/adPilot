using AdPilot.Application.Analytics;
using AdPilot.Application.Anomalies;
using AdPilot.Application.Mcp;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.UnitTests.Analytics;

namespace AdPilot.UnitTests.Mcp;

// T12 test doubles: tenant-aware fake stores so SEC-2 can prove the
// dispatcher scopes by token claims, plus a recording audit writer
// with a fault switch for fail-closed tests. SQLite/fake evidence
// proves application logic only; RLS is CI Testcontainers.

public sealed class TenantFakeAnalyticsStore(ITenantContext tenant)
    : IAnalyticsStore
{
    public Dictionary<Guid, AdditiveTotals> TotalsByOrg { get; } = [];
    public List<CampaignStoreRow> Campaigns { get; } = [];
    public int OverviewCalls { get; private set; }
    public int CampaignCalls { get; private set; }
    public Guid? LastOrganizationId { get; private set; }

    private AdditiveTotals Totals =>
        TotalsByOrg.TryGetValue(tenant.RequireOrganizationId(), out var totals)
            ? totals
            : AdditiveTotals.Zero;

    public Task<OrgAnalyticsInfo> GetOrgInfoAsync(CancellationToken ct) =>
        Task.FromResult(new OrgAnalyticsInfo("INR", null));

    public Task<OverviewStoreData> GetOverviewAsync(
        DateRange range, DateRange previous, CancellationToken ct)
    {
        OverviewCalls++;
        LastOrganizationId = tenant.OrganizationId;
        return Task.FromResult(new OverviewStoreData(
            [Channel.Google],
            [new ChannelTotalsRow(Channel.Google, Totals, true)],
            [new ChannelTotalsRow(
                Channel.Google,
                Totals with { Spend = Totals.Spend / 2 },
                true)]));
    }

    public Task<IReadOnlyList<TrendStoreRow>> GetTrendAsync(
        DateRange range, bool groupByChannel, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TrendStoreRow>>([]);

    public Task<IReadOnlyList<ChannelTotalsRow>> GetChannelsAsync(
        DateRange range, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ChannelTotalsRow>>(
            [new ChannelTotalsRow(Channel.Google, Totals, true)]);

    public Task<CampaignStorePage> GetCampaignsAsync(
        CampaignQuery query, CancellationToken ct)
    {
        CampaignCalls++;
        LastOrganizationId = tenant.OrganizationId;
        var sorted = MetricCalculator.SortCampaigns(
            Campaigns, query.SortField, query.Descending);
        return Task.FromResult(new CampaignStorePage(
            sorted.Take(query.PageSize).ToList(), sorted.Count));
    }

    public Task<CampaignDailyStoreData?> GetCampaignDailyAsync(
        Guid campaignId, DateRange range, CancellationToken ct) =>
        Task.FromResult<CampaignDailyStoreData?>(null);
}

public sealed class FakeAnomalyStore : IAnomalyStore
{
    public List<AnomalyDto> Items { get; } = [];
    public int ListCalls { get; private set; }

    public Task<(IReadOnlyList<AnomalyDto> Items, int Total)> ListAsync(
        AnomalyListQuery query, DateTime nowUtc, CancellationToken ct)
    {
        ListCalls++;
        var filtered = Items
            .Where(a => query.Status is null
                || a.Status == query.Status.Value.ToString())
            .Where(a => query.Severity is null
                || a.Severity == query.Severity.Value.ToString())
            .Where(a => query.From is null || a.MetricDate >= query.From)
            .Where(a => query.To is null || a.MetricDate <= query.To)
            .ToList();
        return Task.FromResult<(
            IReadOnlyList<AnomalyDto>, int)>(
            (filtered.Take(query.PageSize).ToList(), filtered.Count));
    }

    public Task<(AnomalyMutationOutcome, AnomalyDto?)> TransitionAsync(
        Guid anomalyId,
        AnomalyStatus target,
        DateTime? snoozedUntilUtc,
        Guid actorUserId,
        DateTime nowUtc,
        AuditEntry audit,
        CancellationToken ct) =>
        Task.FromResult<(AnomalyMutationOutcome, AnomalyDto?)>(
            (AnomalyMutationOutcome.NotFound, null));
}

public sealed class FakeRecommendationStore : IRecommendationStore
{
    public List<RecommendationDto> Items { get; } = [];
    public int ListCalls { get; private set; }

    public Task<(
        string Currency,
        IReadOnlyList<RecommendationDto> Items,
        int Total)> ListAsync(
        RecommendationStatus status, int limit, CancellationToken ct)
    {
        ListCalls++;
        var filtered = Items
            .Where(r => r.Status == status.ToString().ToLowerInvariant())
            .ToList();
        return Task.FromResult<(
            string, IReadOnlyList<RecommendationDto>, int)>(
            ("INR", filtered.Take(limit).ToList(), filtered.Count));
    }
}

public sealed class RecordingAuditWriter : IAuditWriter
{
    public List<AuditEntry> Entries { get; } = [];
    public bool ThrowOnWrite { get; set; }

    public object Stage(AuditEntry entry)
    {
        Entries.Add(entry);
        return entry;
    }

    public void Unstage(object staged)
    {
        if (staged is AuditEntry entry)
        {
            Entries.Remove(entry);
        }
    }

    public Task WriteAsync(AuditEntry entry, CancellationToken ct)
    {
        if (ThrowOnWrite)
        {
            throw new InvalidOperationException("audit store down (test double)");
        }

        Entries.Add(entry);
        return Task.CompletedTask;
    }
}

/// <summary>Builds a dispatcher over fakes with a fixed clock.</summary>
public sealed class McpHarness
{
    public static readonly Guid OrgA = Guid.Parse(
        "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public static readonly Guid OrgB = Guid.Parse(
        "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public static readonly Guid UserId = Guid.Parse(
        "cccccccc-cccc-cccc-cccc-cccccccccccc");
    public static readonly Guid ReportId = Guid.Parse(
        "dddddddd-dddd-dddd-dddd-dddddddddddd");

    public FakeClock Clock { get; } = new(
        new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    public AmbientTenantContext Tenant { get; } = new();
    public TenantFakeAnalyticsStore AnalyticsStore { get; }
    public FakeAnomalyStore AnomalyStore { get; } = new();
    public FakeRecommendationStore RecommendationStore { get; } = new();
    public RecordingAuditWriter Audit { get; } = new();
    public McpOptions Options { get; } = new()
    {
        SigningKey = "test-only-mcp-signing-key-0123456789abcdef",
        RateLimitPerMinute = 60,
    };
    public McpToolService Service { get; }

    public McpHarness()
    {
        AnalyticsStore = new TenantFakeAnalyticsStore(Tenant);
        AnalyticsStore.TotalsByOrg[OrgA] = new AdditiveTotals(
            Spend: 1000m, Impressions: 10000, Clicks: 500,
            Conversions: 50m, Revenue: 2500m);
        AnalyticsStore.TotalsByOrg[OrgB] = new AdditiveTotals(
            Spend: 9999m, Impressions: 1, Clicks: 1,
            Conversions: 1m, Revenue: 1m);
        var analytics = new AnalyticsService(
            Tenant,
            AnalyticsStore,
            new FakeAnalyticsCache(Clock),
            new AnalyticsStampedeGuard(),
            Clock,
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<AnalyticsService>.Instance);
        Service = new McpToolService(
            analytics,
            new ListAnomalies(Tenant, AnomalyStore, Clock),
            RecommendationStore,
            AnalyticsStore,
            Audit,
            Tenant,
            new McpRateLimiter(Options, Clock),
            new McpToolCallSequencer(Clock),
            Clock,
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<McpToolService>.Instance);
    }

    public ReportTokenClaims Claims(
        Role role = Role.Owner, Guid? org = null, Guid? report = null) =>
        new(UserId, org ?? OrgA, role, report ?? ReportId);
}
