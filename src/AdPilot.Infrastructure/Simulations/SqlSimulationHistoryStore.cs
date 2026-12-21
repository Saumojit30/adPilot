using AdPilot.Application.Analytics;
using AdPilot.Application.Simulations;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;

namespace AdPilot.Infrastructure.Simulations;

/// <summary>
/// Daily channel aggregation for the simulator via TenantScopedSql
/// only (design §2): injected @OrganizationId, composite tenant
/// joins, RLS backstop — exactly the SqlAnalyticsStore pattern.
/// Reporting spend/revenue = Σ(original × stamped FxRate). Channels
/// are those with an ad account (any status), zero-filled by the
/// service when no metric rows fall in the window.
/// </summary>
public sealed class SqlSimulationHistoryStore(TenantScopedSql tenantSql)
    : ISimulationHistoryStore
{
    public async Task<SimulationHistory> GetHistoryAsync(
        DateRange range, CancellationToken ct)
    {
        var channelRows = await tenantSql.QueryAsync<ChannelOnlyRow>(
            """
            SELECT DISTINCT a.Channel AS Channel
            FROM AdAccount a
            WHERE a.OrganizationId = @OrganizationId
            """,
            null, ct);
        var rows = await tenantSql.QueryAsync<DailyChannelRow>(
            """
            SELECT m.MetricDate AS MetricDate, c.Channel AS Channel,
                   COALESCE(SUM(m.Spend * m.FxRate), 0) AS Spend,
                   COALESCE(SUM(m.ConversionValue * m.FxRate), 0) AS Revenue,
                   COALESCE(SUM(m.Conversions), 0) AS Conversions
            FROM DailyCampaignMetric m
            JOIN Campaign c
              ON c.OrganizationId = m.OrganizationId AND c.Id = m.CampaignId
            WHERE m.OrganizationId = @OrganizationId
              AND m.MetricDate >= @From AND m.MetricDate <= @To
            GROUP BY m.MetricDate, c.Channel
            """,
            new
            {
                From = range.From.ToDateTime(TimeOnly.MinValue),
                To = range.To.ToDateTime(TimeOnly.MinValue),
            },
            ct);

        var byChannel = rows
            .GroupBy(r => ParseChannel(r.Channel))
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<SimulationDailyRow>)g
                    .OrderBy(r => r.MetricDate)
                    .Select(r => new SimulationDailyRow(
                        DateOnly.FromDateTime(r.MetricDate),
                        r.Spend, r.Revenue, r.Conversions))
                    .ToList());
        var channels = channelRows
            .Select(r => ParseChannel(r.Channel))
            .Distinct()
            .Select(channel => new ChannelHistory(
                channel,
                byChannel.TryGetValue(channel, out var channelRows2)
                    ? channelRows2
                    : []))
            .ToList();
        return new SimulationHistory(channels);
    }

    private static Channel ParseChannel(string value) =>
        Enum.Parse<Channel>(value, ignoreCase: true);

    private sealed class ChannelOnlyRow
    {
        public string Channel { get; set; } = string.Empty;
    }

    private sealed class DailyChannelRow
    {
        public DateTime MetricDate { get; set; }
        public string Channel { get; set; } = string.Empty;
        public decimal Spend { get; set; }
        public decimal Revenue { get; set; }
        public decimal Conversions { get; set; }
    }
}
