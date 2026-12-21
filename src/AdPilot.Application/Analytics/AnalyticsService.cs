using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AdPilot.Application.AdAccounts;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.Logging;

namespace AdPilot.Application.Analytics;

/// <summary>
/// Query-parameter validation (design §1): both-or-neither dates,
/// ≤366 days, whitelists never silently defaulted, page caps.
/// Errors are field-keyed for the 400 problem-details shape.
/// </summary>
public static class AnalyticsQueryParsing
{
    public static bool TryParseRange(
        string? from, string? to, TimeProvider clock,
        out DateRange range, Dictionary<string, string[]> errors)
    {
        range = default!;
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(to))
        {
            // Decision 5: last 30 days ending yesterday UTC.
            var yesterday = DateOnly.FromDateTime(
                clock.GetUtcNow().UtcDateTime).AddDays(-1);
            range = new DateRange(yesterday.AddDays(-29), yesterday);
            return true;
        }

        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            errors["from"] = ["Provide both from and to, or neither."];
            return false;
        }

        var fromOk = DateOnly.TryParseExact(
            from, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var fromDate);
        var toOk = DateOnly.TryParseExact(
            to, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var toDate);
        if (!fromOk)
        {
            errors["from"] = ["from must be a yyyy-MM-dd date."];
        }

        if (!toOk)
        {
            errors["to"] = ["to must be a yyyy-MM-dd date."];
        }

        if (!fromOk || !toOk)
        {
            return false;
        }

        if (fromDate > toDate)
        {
            errors["from"] = ["from must not be after to."];
            return false;
        }

        range = new DateRange(fromDate, toDate);
        if (range.Days > 366)
        {
            errors["to"] = ["Date range must not exceed 366 days."];
            return false;
        }

        return true;
    }

    public static bool TryParseSort(
        string? sort, out CampaignSortField field, out bool descending,
        Dictionary<string, string[]> errors)
    {
        field = CampaignSortField.Spend;
        descending = true; // default -spend (design §1)
        if (string.IsNullOrWhiteSpace(sort))
        {
            return true;
        }

        var name = sort.Trim();
        descending = name.StartsWith('-');
        if (descending)
        {
            name = name[1..];
        }

        switch (name.ToLowerInvariant())
        {
            case "spend": field = CampaignSortField.Spend; return true;
            case "impressions": field = CampaignSortField.Impressions; return true;
            case "clicks": field = CampaignSortField.Clicks; return true;
            case "conversions": field = CampaignSortField.Conversions; return true;
            case "revenue": field = CampaignSortField.Revenue; return true;
            case "ctr": field = CampaignSortField.Ctr; return true;
            case "cpc": field = CampaignSortField.Cpc; return true;
            case "cpm": field = CampaignSortField.Cpm; return true;
            case "cvr": field = CampaignSortField.Cvr; return true;
            case "cpa": field = CampaignSortField.Cpa; return true;
            case "roas": field = CampaignSortField.Roas; return true;
            case "name": field = CampaignSortField.Name; return true;
            default:
                errors["sort"] = [$"Unknown sort field '{sort}'."];
                return false;
        }
    }

    public static bool TryParsePaging(
        string? page, string? pageSize, out int pageNumber, out int size,
        Dictionary<string, string[]> errors)
    {
        pageNumber = 1;
        size = 25;
        var ok = true;
        if (!string.IsNullOrWhiteSpace(page)
            && (!int.TryParse(page, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out pageNumber)
                || pageNumber < 1))
        {
            errors["page"] = ["page must be an integer ≥ 1."];
            ok = false;
        }

        if (!string.IsNullOrWhiteSpace(pageSize)
            && (!int.TryParse(pageSize, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out size)
                || size < 1 || size > 100))
        {
            errors["pageSize"] = ["pageSize must be between 1 and 100."];
            ok = false;
        }

        return ok;
    }

    public static bool TryParseChannelFilter(
        string? channel, out Channel? parsed,
        Dictionary<string, string[]> errors)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(channel))
        {
            return true;
        }

        if (ChannelParsing.TryParse(channel, out var value))
        {
            parsed = value;
            return true;
        }

        errors["channel"] = ["Channel must be Google, Meta or Amazon."];
        return false;
    }

    public static bool TryParseStatusFilter(
        string? status, out CampaignStatus? parsed,
        Dictionary<string, string[]> errors)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(status))
        {
            return true;
        }

        if (Enum.TryParse<CampaignStatus>(status, ignoreCase: true, out var value)
            && Enum.IsDefined(value))
        {
            parsed = value;
            return true;
        }

        errors["status"] = ["Status must be Active, Paused or Archived."];
        return false;
    }
}

/// <summary>
/// Per-instance stampede guard (design §5): keyed semaphore around
/// compute with double-checked cache read. Singleton; cross-instance
/// duplicate compute is accepted at this scale.
/// </summary>
public sealed class AnalyticsStampedeGuard
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public SemaphoreSlim For(string key) =>
        _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
}

/// <summary>
/// Analytics use cases (FR-4.1–FR-4.4): cache-aside over aggregate
/// DTO JSON, generation invalidation, fail-open on cache failure
/// (decision 3), freshness merged outside the cached payload.
/// Tenant comes only from ITenantContext; canonical parameters
/// (defaults resolved) are hashed into the org-scoped cache key.
/// </summary>
public sealed class AnalyticsService(
    ITenantContext tenant,
    IAnalyticsStore store,
    IAnalyticsCache cache,
    AnalyticsStampedeGuard stampede,
    TimeProvider clock,
    ILogger<AnalyticsService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task<OverviewDto> GetOverviewAsync(
        DateRange range, CancellationToken ct)
    {
        var cached = await CachedAsync(
            "overview", Canonical(range),
            async token =>
            {
                var previous = range.Previous();
                var data = await store.GetOverviewAsync(range, previous, token);
                var info = await store.GetOrgInfoAsync(token);
                var currentByChannel = ByChannel(
                    data.AccountChannels, data.Current);
                var current = Sum(data.Current);
                var prior = Sum(data.Previous);
                return new OverviewCachedDto(
                    DateRangeDto.Of(range),
                    DateRangeDto.Of(previous),
                    info.Currency,
                    MetricCalculator.ToOverviewTotals(current, prior),
                    currentByChannel);
            },
            ct);

        // Freshness is never cached (design §3): computed per request.
        var info = await store.GetOrgInfoAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var isStale = info.LastSyncUtc is null
            || now - info.LastSyncUtc.Value > TimeSpan.FromHours(36);
        return new OverviewDto(
            cached.Range,
            cached.PreviousRange,
            cached.Currency,
            FormatUtc(now),
            cached.Totals,
            cached.ByChannel,
            info.LastSyncUtc is null ? null : FormatUtc(info.LastSyncUtc.Value),
            isStale);
    }

    public Task<TrendDto> GetTrendAsync(
        DateRange range, AnalyticsMetric metric, bool groupByChannel,
        CancellationToken ct) =>
        CachedAsync(
            "trend",
            Canonical(range)
                + $"&groupBy={(groupByChannel ? "channel" : "none")}"
                + $"&metric={AnalyticsMetricParsing.Name(metric)}",
            async token =>
            {
                var info = await store.GetOrgInfoAsync(token);
                var rows = await store.GetTrendAsync(range, groupByChannel, token);
                if (!groupByChannel)
                {
                    var points = MetricCalculator.ZeroFill(
                            range,
                            rows.Select(r => new DailyStoreRow(r.Date, r.Totals)))
                        .Select(p => new TrendPointDto(
                            p.Date.ToString("yyyy-MM-dd"),
                            MetricCalculator.FormatValue(metric, p.Totals),
                            p.HasData))
                        .ToList();
                    return new TrendDto(
                        DateRangeDto.Of(range),
                        AnalyticsMetricParsing.Name(metric),
                        "none", info.Currency, points, null);
                }

                var channels = rows
                    .Where(r => r.Channel is not null)
                    .Select(r => r.Channel!.Value)
                    .Distinct()
                    .OrderBy(c => c.ToString(), StringComparer.Ordinal)
                    .ToList();
                // Channel split sums to the ungrouped total per day by
                // construction (US-4): same rows, grouped; zero-filled
                // per channel so series align date-for-date.
                var series = channels.Select(channel =>
                {
                    var channelRows = rows
                        .Where(r => r.Channel == channel)
                        .Select(r => new DailyStoreRow(r.Date, r.Totals));
                    var points = MetricCalculator.ZeroFill(range, channelRows)
                        .Select(p => new TrendPointDto(
                            p.Date.ToString("yyyy-MM-dd"),
                            MetricCalculator.FormatValue(metric, p.Totals),
                            p.HasData))
                        .ToList();
                    return new TrendSeriesDto(
                        channel.ToString().ToLowerInvariant(), points);
                }).ToList();
                return new TrendDto(
                    DateRangeDto.Of(range),
                    AnalyticsMetricParsing.Name(metric),
                    "channel", info.Currency, null, series);
            },
            ct);

    public Task<ChannelsDto> GetChannelsAsync(
        DateRange range, CancellationToken ct) =>
        CachedAsync(
            "channels", Canonical(range),
            async token =>
            {
                var info = await store.GetOrgInfoAsync(token);
                var rows = await store.GetChannelsAsync(range, token);
                return new ChannelsDto(
                    DateRangeDto.Of(range),
                    info.Currency,
                    rows.OrderBy(r => r.Channel.ToString(), StringComparer.Ordinal)
                        .Select(r => MetricCalculator.ToChannelDto(
                            r.Channel, r.Totals))
                        .ToList());
            },
            ct);

    public Task<CampaignsDto> GetCampaignsAsync(
        CampaignQuery query, CancellationToken ct)
    {
        var canonical = Canonical(query.Range)
            + $"&channel={query.Channel?.ToString().ToLowerInvariant() ?? ""}"
            + $"&page={query.Page}&pageSize={query.PageSize}"
            + $"&search={(query.Search ?? "").Trim().ToLowerInvariant()}"
            + $"&sort={(query.Descending ? "-" : "")}"
            + query.SortField.ToString().ToLowerInvariant()
            + $"&status={query.Status?.ToString().ToLowerInvariant() ?? ""}";
        return CachedAsync(
            "campaigns", canonical,
            async token =>
            {
                var info = await store.GetOrgInfoAsync(token);
                var page = await store.GetCampaignsAsync(query, token);
                return new CampaignsDto(
                    DateRangeDto.Of(query.Range),
                    info.Currency,
                    page.Items.Select(ToCampaignDto).ToList(),
                    query.Page, query.PageSize, page.Total);
            },
            ct);
    }

    /// <summary>Null = identical 404 (nonexistent or cross-tenant).</summary>
    public async Task<CampaignDailyDto?> GetCampaignDailyAsync(
        Guid campaignId, DateRange range, CancellationToken ct)
    {
        var canonical = Canonical(range) + $"&campaignId={campaignId:D}";
        var organizationId = tenant.RequireOrganizationId();
        var entry = await TryGetAsync(organizationId, "campaign-daily", canonical, ct);
        if (entry.Value is not null)
        {
            return JsonSerializer.Deserialize<CampaignDailyDto>(
                entry.Value, JsonOptions);
        }

        var gate = stampede.For(
            AnalyticsCacheKey.Build(
                organizationId, entry.Generation, "campaign-daily", canonical));
        // Decoupled from client disconnect (CI 50805278599): the
        // gate wait and compute below must complete and fill the
        // cache even if the browser aborts/remounts mid-load.
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            entry = await TryGetAsync(
                organizationId, "campaign-daily", canonical, ct);
            if (entry.Value is not null)
            {
                return JsonSerializer.Deserialize<CampaignDailyDto>(
                    entry.Value, JsonOptions);
            }

            using var computeCts = new CancellationTokenSource(ComputeTimeout);
            var data = await store.GetCampaignDailyAsync(
                campaignId, range, computeCts.Token);
            if (data is null)
            {
                return null; // 404s are not cached.
            }

            var info = await store.GetOrgInfoAsync(computeCts.Token);
            var days = MetricCalculator.ZeroFill(range, data.Days)
                .Select(p =>
                {
                    var block = MetricCalculator.ToBlock(p.Totals);
                    return new CampaignDayDto(
                        p.Date.ToString("yyyy-MM-dd"), p.HasData,
                        block.Spend, block.Impressions, block.Clicks,
                        block.Conversions, block.Revenue, block.CtrPct,
                        block.Cpc, block.Cpm, block.CvrPct, block.Cpa,
                        block.Roas);
                })
                .ToList();
            var dto = new CampaignDailyDto(
                data.Header, DateRangeDto.Of(range), info.Currency, days);
            await TrySetAsync(
                organizationId, entry.Generation, "campaign-daily",
                canonical, JsonSerializer.Serialize(dto, JsonOptions),
                CancellationToken.None);
            return dto;
        }
        finally
        {
            gate.Release();
        }
    }

    // Bounded compute budget, independent of the request token:
    // a browser abort/remount must not strand the cache empty for
    // every reload (CI 50805278599). 30s is far above observed
    // aggregate query time; SQL command timeout is the backstop.
    private static readonly TimeSpan ComputeTimeout = TimeSpan.FromSeconds(30);

    private async Task<T> CachedAsync<T>(
        string endpoint, string canonicalParams,
        Func<CancellationToken, Task<T>> compute, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var entry = await TryGetAsync(
            organizationId, endpoint, canonicalParams, ct);
        if (entry.Value is not null)
        {
            return JsonSerializer.Deserialize<T>(entry.Value, JsonOptions)!;
        }

        var gate = stampede.For(AnalyticsCacheKey.Build(
            organizationId, entry.Generation, endpoint, canonicalParams));
        // Gate wait decoupled from client disconnect: the holder's
        // compute is bounded by ComputeTimeout, so this wait is
        // bounded in practice and the double-checked read below
        // normally hits the entry the holder just filled.
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            // Double-checked read: another request may have filled it.
            entry = await TryGetAsync(
                organizationId, endpoint, canonicalParams, ct);
            if (entry.Value is not null)
            {
                return JsonSerializer.Deserialize<T>(entry.Value, JsonOptions)!;
            }

            using var computeCts = new CancellationTokenSource(ComputeTimeout);
            var value = await compute(computeCts.Token);
            await TrySetAsync(
                organizationId, entry.Generation, endpoint, canonicalParams,
                JsonSerializer.Serialize(value, JsonOptions),
                CancellationToken.None);
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AnalyticsCacheEntry> TryGetAsync(
        Guid organizationId, string endpoint, string canonicalParams,
        CancellationToken ct)
    {
        try
        {
            return await cache.GetAsync(
                organizationId, endpoint, canonicalParams, ct);
        }
        catch (Exception ex)
        {
            // Fail open (decision 3): cache failure never fails a read,
            // cancellation included \u2014 a cache-internal
            // TaskCanceledException (CI 50793379846) is not caller
            // cancellation. Compute below is decoupled from the
            // request token entirely (CI 50805278599).
            logger.LogWarning(
                ex, "Analytics cache read failed for {Endpoint}; serving uncached.",
                endpoint);
            return new AnalyticsCacheEntry(null, 0);
        }
    }

    private async Task TrySetAsync(
        Guid organizationId, long generation, string endpoint,
        string canonicalParams, string value, CancellationToken ct)
    {
        try
        {
            await cache.SetAsync(
                organizationId, generation, endpoint, canonicalParams, value, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Analytics cache write failed for {Endpoint}; continuing.",
                endpoint);
        }
    }

    private static string Canonical(DateRange range) =>
        $"from={range.From:yyyy-MM-dd}&to={range.To:yyyy-MM-dd}";

    private static AdditiveTotals Sum(IEnumerable<ChannelTotalsRow> rows) =>
        rows.Aggregate(
            AdditiveTotals.Zero, (acc, row) => acc.Plus(row.Totals));

    private static IReadOnlyList<ChannelTotalsDto> ByChannel(
        IReadOnlyList<Channel> accountChannels,
        IReadOnlyList<ChannelTotalsRow> rows)
    {
        var byChannel = rows.ToDictionary(r => r.Channel, r => r.Totals);
        return accountChannels
            .Distinct()
            .OrderBy(c => c.ToString(), StringComparer.Ordinal)
            .Select(channel => MetricCalculator.ToChannelDto(
                channel,
                byChannel.TryGetValue(channel, out var totals)
                    ? totals
                    : AdditiveTotals.Zero))
            .ToList();
    }

    private static CampaignRowDto ToCampaignDto(CampaignStoreRow row)
    {
        var block = MetricCalculator.ToBlock(row.Totals);
        return new CampaignRowDto(
            row.Id, row.Name,
            row.Channel.ToString().ToLowerInvariant(),
            row.Status.ToString(),
            row.AdAccountId, row.AdAccountName,
            block.Spend, block.Impressions, block.Clicks,
            block.Conversions, block.Revenue, block.CtrPct, block.Cpc,
            block.Cpm, block.CvrPct, block.Cpa, block.Roas);
    }

    private static string FormatUtc(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc)
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
