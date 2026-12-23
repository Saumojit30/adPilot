using AdPilot.Application.Analytics;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Analytics;

/// <summary>
/// Analytics aggregation via TenantScopedSql only (design §4,
/// decision 6): every query carries the injected @OrganizationId
/// predicate, runs over the EF connection so RLS backstops it, and
/// joins carry composite tenant keys. Sort fragments are fixed
/// strings from a whitelist — never built from input. Reporting
/// spend/revenue = Σ(original × stamped FxRate); ratios are derived
/// in the Application calculator from these additive sums, except
/// campaign sort keys, which SQL computes only to order rows.
/// </summary>
public sealed class SqlAnalyticsStore(
    AdPilotDbContext db, TenantScopedSql tenantSql, ITenantContext tenant)
    : IAnalyticsStore
{
    private const string Sums = """
        COALESCE(SUM(m.Spend * m.FxRate), 0) AS Spend,
        COALESCE(SUM(m.Impressions), 0) AS Impressions,
        COALESCE(SUM(m.Clicks), 0) AS Clicks,
        COALESCE(SUM(m.Conversions), 0) AS Conversions,
        COALESCE(SUM(m.ConversionValue * m.FxRate), 0) AS Revenue,
        COUNT(m.Id) AS [RowCount]
        """;

    public async Task<OrgAnalyticsInfo> GetOrgInfoAsync(CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        // Organization is the tenant itself (not RLS-protected); the
        // explicit id comes from validated claims, never the client.
        var currency = await db.Organizations.AsNoTracking()
            .Where(o => o.Id == organizationId)
            .Select(o => o.ReportingCurrency)
            .FirstOrDefaultAsync(ct) ?? string.Empty;
        var lastSync = await db.AdAccounts.AsNoTracking()
            .MaxAsync(a => a.LastSyncUtc, ct);
        return new OrgAnalyticsInfo(currency, lastSync);
    }

    public async Task<OverviewStoreData> GetOverviewAsync(
        DateRange range, DateRange previous, CancellationToken ct)
    {
        var accountChannels = await AccountChannelsAsync(ct);
        // One grouped scan over current + previous, CASE-split by
        // period (design §4); channel split sums to total by
        // construction (US-4).
        var rows = await tenantSql.QueryAsync<OverviewRow>(
            $"""
            SELECT c.Channel AS Channel,
                   CASE WHEN m.MetricDate >= @From THEN 0 ELSE 1 END AS IsPrevious,
                   {Sums}
            FROM DailyCampaignMetric m
            JOIN Campaign c
              ON c.OrganizationId = m.OrganizationId AND c.Id = m.CampaignId
            WHERE m.OrganizationId = @OrganizationId
              AND m.MetricDate >= @PreviousFrom AND m.MetricDate <= @To
            GROUP BY c.Channel,
                     CASE WHEN m.MetricDate >= @From THEN 0 ELSE 1 END
            """,
            new
            {
                From = range.From.ToDateTime(TimeOnly.MinValue),
                To = range.To.ToDateTime(TimeOnly.MinValue),
                PreviousFrom = previous.From.ToDateTime(TimeOnly.MinValue),
            },
            ct);
        return new OverviewStoreData(
            accountChannels,
            rows.Where(r => r.IsPrevious == 0).Select(ToChannelRow).ToList(),
            rows.Where(r => r.IsPrevious != 0).Select(ToChannelRow).ToList());
    }

    public async Task<IReadOnlyList<TrendStoreRow>> GetTrendAsync(
        DateRange range, bool groupByChannel, CancellationToken ct)
    {
        if (!groupByChannel)
        {
            var rows = await tenantSql.QueryAsync<TrendRow>(
                $"""
                SELECT m.MetricDate AS MetricDate, {Sums}
                FROM DailyCampaignMetric m
                WHERE m.OrganizationId = @OrganizationId
                  AND m.MetricDate >= @From AND m.MetricDate <= @To
                GROUP BY m.MetricDate
                """,
                RangeParameters(range), ct);
            return rows.Select(r => new TrendStoreRow(
                DateOnly.FromDateTime(r.MetricDate), null, r.ToTotals())).ToList();
        }

        var grouped = await tenantSql.QueryAsync<ChannelTrendRow>(
            $"""
            SELECT m.MetricDate AS MetricDate, c.Channel AS Channel, {Sums}
            FROM DailyCampaignMetric m
            JOIN Campaign c
              ON c.OrganizationId = m.OrganizationId AND c.Id = m.CampaignId
            WHERE m.OrganizationId = @OrganizationId
              AND m.MetricDate >= @From AND m.MetricDate <= @To
            GROUP BY m.MetricDate, c.Channel
            """,
            RangeParameters(range), ct);
        return grouped.Select(r => new TrendStoreRow(
            DateOnly.FromDateTime(r.MetricDate),
            ParseChannel(r.Channel), r.ToTotals())).ToList();
    }

    public async Task<IReadOnlyList<ChannelTotalsRow>> GetChannelsAsync(
        DateRange range, CancellationToken ct)
    {
        // One row per channel with an ad account (any status),
        // zero-filled when no metric rows fall in range (design §3).
        var rows = await tenantSql.QueryAsync<ChannelRow>(
            $"""
            SELECT a.Channel AS Channel, {Sums}
            FROM AdAccount a
            LEFT JOIN Campaign c
              ON c.OrganizationId = a.OrganizationId AND c.AdAccountId = a.Id
            LEFT JOIN DailyCampaignMetric m
              ON m.OrganizationId = c.OrganizationId AND m.CampaignId = c.Id
             AND m.MetricDate >= @From AND m.MetricDate <= @To
            WHERE a.OrganizationId = @OrganizationId
            GROUP BY a.Channel
            """,
            RangeParameters(range), ct);
        return rows.Select(r => new ChannelTotalsRow(
            ParseChannel(r.Channel), r.ToTotals(), r.RowCount > 0)).ToList();
    }

    public async Task<CampaignStorePage> GetCampaignsAsync(
        CampaignQuery query, CancellationToken ct)
    {
        var sortFragment = SortFragment(query.SortField, query.Descending);
        var rows = await tenantSql.QueryAsync<CampaignRow>(
            $"""
            WITH Aggregated AS (
                SELECT c.Id AS Id, c.Name AS Name, c.Channel AS Channel,
                       c.Status AS Status, c.AdAccountId AS AdAccountId,
                       a.DisplayName AS AdAccountName, {Sums}
                FROM Campaign c
                JOIN AdAccount a
                  ON a.OrganizationId = c.OrganizationId AND a.Id = c.AdAccountId
                LEFT JOIN DailyCampaignMetric m
                  ON m.OrganizationId = c.OrganizationId AND m.CampaignId = c.Id
                 AND m.MetricDate >= @From AND m.MetricDate <= @To
                WHERE c.OrganizationId = @OrganizationId
                  AND (@Channel IS NULL OR c.Channel = @Channel)
                  AND (@Status IS NULL OR c.Status = @Status)
                  AND (@Search IS NULL OR c.Name LIKE @Search ESCAPE '\')
                GROUP BY c.Id, c.Name, c.Channel, c.Status,
                         c.AdAccountId, a.DisplayName
            ),
            Paged AS (
                SELECT *, COUNT(*) OVER () AS TotalCount,
                       ROW_NUMBER() OVER (ORDER BY {sortFragment}, Id) AS RowNum
                FROM Aggregated
            )
            SELECT * FROM Paged
            WHERE RowNum > @Offset AND RowNum <= @Offset + @PageSize
            ORDER BY RowNum
            """,
            new
            {
                From = query.Range.From.ToDateTime(TimeOnly.MinValue),
                To = query.Range.To.ToDateTime(TimeOnly.MinValue),
                Channel = query.Channel?.ToString(),
                Status = query.Status?.ToString(),
                Search = SearchPattern(query.Search),
                Offset = (query.Page - 1) * query.PageSize,
                query.PageSize,
            },
            ct);
        return new CampaignStorePage(
            rows.Select(r => new CampaignStoreRow(
                r.Id, r.Name, ParseChannel(r.Channel),
                Enum.Parse<CampaignStatus>(r.Status),
                r.AdAccountId, r.AdAccountName, r.ToTotals(),
                r.RowCount > 0)).ToList(),
            rows.FirstOrDefault()?.TotalCount ?? 0);
    }

    public async Task<CampaignDailyStoreData?> GetCampaignDailyAsync(
        Guid campaignId, DateRange range, CancellationToken ct)
    {
        // EF global filter scopes to the tenant: another tenant's id
        // is the identical null as nonexistent (identical 404).
        var header = await db.Campaigns.AsNoTracking()
            .Where(c => c.Id == campaignId)
            .Join(
                db.AdAccounts.AsNoTracking(),
                c => c.AdAccountId, a => a.Id,
                (c, a) => new CampaignHeaderDto(
                    c.Id, c.Name,
                    c.Channel.ToString().ToLowerInvariant(),
                    c.Status.ToString(), a.Id, a.DisplayName))
            .FirstOrDefaultAsync(ct);
        if (header is null)
        {
            return null;
        }

        var rows = await tenantSql.QueryAsync<TrendRow>(
            $"""
            SELECT m.MetricDate AS MetricDate, {Sums}
            FROM DailyCampaignMetric m
            WHERE m.OrganizationId = @OrganizationId
              AND m.CampaignId = @CampaignId
              AND m.MetricDate >= @From AND m.MetricDate <= @To
            GROUP BY m.MetricDate
            """,
            new
            {
                CampaignId = campaignId,
                From = range.From.ToDateTime(TimeOnly.MinValue),
                To = range.To.ToDateTime(TimeOnly.MinValue),
            },
            ct);
        return new CampaignDailyStoreData(
            header,
            rows.Select(r => new DailyStoreRow(
                DateOnly.FromDateTime(r.MetricDate), r.ToTotals())).ToList());
    }

    private async Task<IReadOnlyList<Channel>> AccountChannelsAsync(
        CancellationToken ct)
    {
        var rows = await tenantSql.QueryAsync<ChannelOnlyRow>(
            """
            SELECT DISTINCT a.Channel AS Channel
            FROM AdAccount a
            WHERE a.OrganizationId = @OrganizationId
            """,
            null, ct);
        return rows.Select(r => ParseChannel(r.Channel)).ToList();
    }

    private static object RangeParameters(DateRange range) => new
    {
        From = range.From.ToDateTime(TimeOnly.MinValue),
        To = range.To.ToDateTime(TimeOnly.MinValue),
    };

    private static Channel ParseChannel(string value) =>
        Enum.Parse<Channel>(value, ignoreCase: true);

    private static ChannelTotalsRow ToChannelRow(OverviewRow row) => new(
        ParseChannel(row.Channel), row.ToTotals(), row.RowCount > 0);

    private static string? SearchPattern(string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return null;
        }

        // Escape LIKE wildcards; the value stays a bound parameter.
        var escaped = search.Trim()
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);
        return $"%{escaped}%";
    }

    /// <summary>
    /// Fixed sort fragments from the whitelist (never input-built).
    /// Null ratios sort last in both directions; caller appends the
    /// campaign-id tie-break. Ratio keys are decimal, never float.
    /// </summary>
    internal static string SortFragment(
        CampaignSortField field, bool descending)
    {
        var direction = descending ? "DESC" : "ASC";
        return field switch
        {
            CampaignSortField.Spend => $"Spend {direction}",
            CampaignSortField.Impressions => $"Impressions {direction}",
            CampaignSortField.Clicks => $"Clicks {direction}",
            CampaignSortField.Conversions => $"Conversions {direction}",
            CampaignSortField.Revenue => $"Revenue {direction}",
            CampaignSortField.Name => $"Name {direction}",
            CampaignSortField.Ctr => NullsLast(
                "CAST(Clicks AS decimal(38,10)) * 100 / NULLIF(Impressions, 0)",
                direction),
            CampaignSortField.Cpc => NullsLast(
                "Spend / NULLIF(CAST(Clicks AS decimal(38,10)), 0)", direction),
            CampaignSortField.Cpm => NullsLast(
                "Spend * 1000 / NULLIF(CAST(Impressions AS decimal(38,10)), 0)",
                direction),
            CampaignSortField.Cvr => NullsLast(
                "Conversions * 100 / NULLIF(CAST(Clicks AS decimal(38,10)), 0)",
                direction),
            CampaignSortField.Cpa => NullsLast(
                "Spend / NULLIF(Conversions, 0)", direction),
            _ => NullsLast("Revenue / NULLIF(Spend, 0)", direction),
        };

        static string NullsLast(string expression, string direction) =>
            $"CASE WHEN ({expression}) IS NULL THEN 1 ELSE 0 END, " +
            $"({expression}) {direction}";
    }

    // Dapper row shapes; property names match SELECT aliases.
    private class SumsRow
    {
        public decimal Spend { get; set; }
        public long Impressions { get; set; }
        public long Clicks { get; set; }
        public decimal Conversions { get; set; }
        public decimal Revenue { get; set; }
        public int RowCount { get; set; }

        public AdditiveTotals ToTotals() => new(
            Spend, Impressions, Clicks, Conversions, Revenue);
    }

    private sealed class OverviewRow : SumsRow
    {
        public string Channel { get; set; } = string.Empty;
        public int IsPrevious { get; set; }
    }

    private sealed class ChannelRow : SumsRow
    {
        public string Channel { get; set; } = string.Empty;
    }

    private sealed class ChannelOnlyRow
    {
        public string Channel { get; set; } = string.Empty;
    }

    private sealed class TrendRow : SumsRow
    {
        public DateTime MetricDate { get; set; }
    }

    private sealed class ChannelTrendRow : SumsRow
    {
        public DateTime MetricDate { get; set; }
        public string Channel { get; set; } = string.Empty;
    }

    private sealed class CampaignRow : SumsRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Channel { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public Guid AdAccountId { get; set; }
        public string AdAccountName { get; set; } = string.Empty;
        public int TotalCount { get; set; }
    }
}
