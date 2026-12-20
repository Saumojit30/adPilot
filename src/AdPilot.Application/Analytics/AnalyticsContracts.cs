using System.Security.Cryptography;
using System.Text;
using AdPilot.Domain;

namespace AdPilot.Application.Analytics;

// T7 analytics contracts (FR-4.1–FR-4.4, design §1–§5): DTOs with
// decimal-string money (api-contract overview example shape), the
// aggregation store door (TenantScopedSql implementation in
// Infrastructure), and the cache door whose key design is a tenant-
// isolation surface (G2): organization id is mandatory in every key.

/// <summary>Inclusive date range, both ends yyyy-MM-dd.</summary>
public sealed record DateRange(DateOnly From, DateOnly To)
{
    public int Days => To.DayNumber - From.DayNumber + 1;

    /// <summary>Equal-length range immediately preceding From (design §3).</summary>
    public DateRange Previous() =>
        new(From.AddDays(-Days), From.AddDays(-1));
}

public sealed record DateRangeDto(string From, string To)
{
    public static DateRangeDto Of(DateRange range) => new(
        range.From.ToString("yyyy-MM-dd"),
        range.To.ToString("yyyy-MM-dd"));
}

/// <summary>
/// Additive sums over metric rows in a range. Spend/Revenue are
/// reporting-currency (Σ original × stamped FxRate, T6); ratios are
/// never stored here — MetricCalculator derives them from these sums.
/// </summary>
public sealed record AdditiveTotals(
    decimal Spend,
    long Impressions,
    long Clicks,
    decimal Conversions,
    decimal Revenue)
{
    public static readonly AdditiveTotals Zero = new(0m, 0, 0, 0m, 0m);

    public AdditiveTotals Plus(AdditiveTotals other) => new(
        Spend + other.Spend,
        Impressions + other.Impressions,
        Clicks + other.Clicks,
        Conversions + other.Conversions,
        Revenue + other.Revenue);
}

/// <summary>Flat totals block: decimal strings, null undefined ratios.</summary>
public sealed record TotalsBlockDto(
    string Spend,
    long Impressions,
    long Clicks,
    string Conversions,
    string Revenue,
    string? CtrPct,
    string? Cpc,
    string? Cpm,
    string? CvrPct,
    string? Cpa,
    string? Roas);

/// <summary>One overview metric with previous-period comparison.</summary>
public sealed record MetricChangeDto(
    object? Value, object? Previous, decimal? ChangePct);

public sealed record OverviewTotalsDto(
    MetricChangeDto Spend,
    MetricChangeDto Impressions,
    MetricChangeDto Clicks,
    MetricChangeDto Conversions,
    MetricChangeDto Revenue,
    MetricChangeDto CtrPct,
    MetricChangeDto Cpc,
    MetricChangeDto Cpm,
    MetricChangeDto CvrPct,
    MetricChangeDto Cpa,
    MetricChangeDto Roas);

public sealed record ChannelTotalsDto(
    string Channel,
    string Spend,
    long Impressions,
    long Clicks,
    string Conversions,
    string Revenue,
    string? CtrPct,
    string? Cpc,
    string? Cpm,
    string? CvrPct,
    string? Cpa,
    string? Roas);

/// <summary>
/// Overview payload minus freshness: this exact shape is what the
/// cache stores. Freshness fields are merged after retrieval so
/// staleness never lags the TTL (design §3/§5).
/// </summary>
public sealed record OverviewCachedDto(
    DateRangeDto Range,
    DateRangeDto PreviousRange,
    string Currency,
    OverviewTotalsDto Totals,
    IReadOnlyList<ChannelTotalsDto> ByChannel);

public sealed record OverviewDto(
    DateRangeDto Range,
    DateRangeDto PreviousRange,
    string Currency,
    string AsOfUtc,
    OverviewTotalsDto Totals,
    IReadOnlyList<ChannelTotalsDto> ByChannel,
    string? LastSyncUtc,
    bool IsStale);

public sealed record TrendPointDto(string Date, object? Value, bool HasData);

public sealed record TrendSeriesDto(
    string Channel, IReadOnlyList<TrendPointDto> Points);

public sealed record TrendDto(
    DateRangeDto Range,
    string Metric,
    string GroupBy,
    string Currency,
    IReadOnlyList<TrendPointDto>? Points,
    IReadOnlyList<TrendSeriesDto>? Series);

public sealed record ChannelsDto(
    DateRangeDto Range,
    string Currency,
    IReadOnlyList<ChannelTotalsDto> Items);

public sealed record CampaignRowDto(
    Guid Id,
    string Name,
    string Channel,
    string Status,
    Guid AdAccountId,
    string AdAccountName,
    string Spend,
    long Impressions,
    long Clicks,
    string Conversions,
    string Revenue,
    string? CtrPct,
    string? Cpc,
    string? Cpm,
    string? CvrPct,
    string? Cpa,
    string? Roas);

public sealed record CampaignsDto(
    DateRangeDto Range,
    string Currency,
    IReadOnlyList<CampaignRowDto> Items,
    int Page,
    int PageSize,
    int Total);

public sealed record CampaignHeaderDto(
    Guid Id,
    string Name,
    string Channel,
    string Status,
    Guid AdAccountId,
    string AdAccountName);

public sealed record CampaignDayDto(
    string Date,
    bool HasData,
    string Spend,
    long Impressions,
    long Clicks,
    string Conversions,
    string Revenue,
    string? CtrPct,
    string? Cpc,
    string? Cpm,
    string? CvrPct,
    string? Cpa,
    string? Roas);

public sealed record CampaignDailyDto(
    CampaignHeaderDto Campaign,
    DateRangeDto Range,
    string Currency,
    IReadOnlyList<CampaignDayDto> Days);

/// <summary>Whitelisted trend metrics (design §1); unknown = 400.</summary>
public enum AnalyticsMetric
{
    Spend,
    Impressions,
    Clicks,
    Conversions,
    Revenue,
    Ctr,
    Cpc,
    Cpm,
    Cvr,
    Cpa,
    Roas,
}

public static class AnalyticsMetricParsing
{
    public static bool TryParse(string? value, out AnalyticsMetric metric)
    {
        metric = AnalyticsMetric.Spend;
        switch (value?.Trim().ToLowerInvariant())
        {
            case "spend": metric = AnalyticsMetric.Spend; return true;
            case "impressions": metric = AnalyticsMetric.Impressions; return true;
            case "clicks": metric = AnalyticsMetric.Clicks; return true;
            case "conversions": metric = AnalyticsMetric.Conversions; return true;
            case "revenue": metric = AnalyticsMetric.Revenue; return true;
            case "ctr": metric = AnalyticsMetric.Ctr; return true;
            case "cpc": metric = AnalyticsMetric.Cpc; return true;
            case "cpm": metric = AnalyticsMetric.Cpm; return true;
            case "cvr": metric = AnalyticsMetric.Cvr; return true;
            case "cpa": metric = AnalyticsMetric.Cpa; return true;
            case "roas": metric = AnalyticsMetric.Roas; return true;
            default: return false;
        }
    }

    public static string Name(AnalyticsMetric metric) =>
        metric.ToString().ToLowerInvariant();
}

/// <summary>Whitelisted campaign sort fields (design §1).</summary>
public enum CampaignSortField
{
    Spend,
    Impressions,
    Clicks,
    Conversions,
    Revenue,
    Ctr,
    Cpc,
    Cpm,
    Cvr,
    Cpa,
    Roas,
    Name,
}

public sealed record CampaignQuery(
    DateRange Range,
    Channel? Channel,
    CampaignStatus? Status,
    string? Search,
    CampaignSortField SortField,
    bool Descending,
    int Page,
    int PageSize);

/// <summary>Org reporting currency + last successful sync (freshness).</summary>
public sealed record OrgAnalyticsInfo(string Currency, DateTime? LastSyncUtc);

public sealed record ChannelTotalsRow(
    Channel Channel, AdditiveTotals Totals, bool HasData);

public sealed record OverviewStoreData(
    IReadOnlyList<Channel> AccountChannels,
    IReadOnlyList<ChannelTotalsRow> Current,
    IReadOnlyList<ChannelTotalsRow> Previous);

public sealed record TrendStoreRow(
    DateOnly Date, Channel? Channel, AdditiveTotals Totals);

public sealed record CampaignStoreRow(
    Guid Id,
    string Name,
    Channel Channel,
    CampaignStatus Status,
    Guid AdAccountId,
    string AdAccountName,
    AdditiveTotals Totals,
    bool HasData);

public sealed record CampaignStorePage(
    IReadOnlyList<CampaignStoreRow> Items, int Total);

public sealed record DailyStoreRow(DateOnly Date, AdditiveTotals Totals);

public sealed record CampaignDailyStoreData(
    CampaignHeaderDto Header, IReadOnlyList<DailyStoreRow> Days);

/// <summary>
/// Aggregation door. The production implementation issues raw SQL
/// only through TenantScopedSql (injected @OrganizationId + RLS
/// backstop); the tenant comes from ITenantContext, never a
/// parameter. Local tests substitute a fake (SQLite SUM over
/// decimals risks float affinity — design §4 honesty rule).
/// </summary>
public interface IAnalyticsStore
{
    Task<OrgAnalyticsInfo> GetOrgInfoAsync(CancellationToken ct);

    Task<OverviewStoreData> GetOverviewAsync(
        DateRange range, DateRange previous, CancellationToken ct);

    Task<IReadOnlyList<TrendStoreRow>> GetTrendAsync(
        DateRange range, bool groupByChannel, CancellationToken ct);

    Task<IReadOnlyList<ChannelTotalsRow>> GetChannelsAsync(
        DateRange range, CancellationToken ct);

    Task<CampaignStorePage> GetCampaignsAsync(
        CampaignQuery query, CancellationToken ct);

    /// <summary>Null when nonexistent OR another tenant's (identical 404).</summary>
    Task<CampaignDailyStoreData?> GetCampaignDailyAsync(
        Guid campaignId, DateRange range, CancellationToken ct);
}

/// <summary>Cache read result; generation pins the write that follows.</summary>
public sealed record AnalyticsCacheEntry(string? Value, long Generation);

/// <summary>
/// Aggregate cache door (design §5). Implementations fail open:
/// Redis failure returns a miss / no-ops, never fails the read.
/// Invalidation increments the per-org generation, orphaning prior
/// entries to TTL expiry — no KEYS/SCAN anywhere.
/// </summary>
public interface IAnalyticsCache
{
    Task<AnalyticsCacheEntry> GetAsync(
        Guid organizationId, string endpoint, string canonicalParams,
        CancellationToken ct);

    Task SetAsync(
        Guid organizationId, long generation, string endpoint,
        string canonicalParams, string value, CancellationToken ct);

    Task InvalidateAsync(Guid organizationId, CancellationToken ct);
}

/// <summary>Invalidation door used by connect/disconnect/purge + sync hook.</summary>
public interface IAnalyticsCacheInvalidator
{
    Task InvalidateAsync(Guid organizationId, CancellationToken ct);
}

/// <summary>
/// Cache key design (G2): organization id is mandatory and
/// first-class — a key without it is a cross-tenant leak bypassing
/// both T3 barriers. Canonical params are hashed so key length is
/// bounded; defaults are resolved before hashing (service rule).
/// </summary>
public static class AnalyticsCacheKey
{
    public static string GenerationKey(Guid organizationId) =>
        $"v1:analytics:{organizationId:D}:gen";

    public static string Build(
        Guid organizationId, long generation, string endpoint,
        string canonicalParams) =>
        $"v1:analytics:{organizationId:D}:{generation}:{endpoint}:" +
        Hash(canonicalParams);

    public static string Hash(string canonicalParams) =>
        Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonicalParams)))
            .ToLowerInvariant();
}

/// <summary>Cache knobs; default TTL is decision 4 (15-min backstop).</summary>
public sealed record AnalyticsCacheOptions
{
    public TimeSpan Ttl { get; init; } = TimeSpan.FromMinutes(15);
}
