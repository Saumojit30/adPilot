using System.Globalization;
using AdPilot.Domain;

namespace AdPilot.Application.Analytics;

/// <summary>
/// The pinned metric definitions (design §3), reused by T9/T12/T16:
/// ratios derived from summed values only (never averaged, never
/// stored), division by zero = null ratio (decision 1), previous-
/// period changePct null when previous is 0/null, zero-fill +
/// hasData for missing days (decision 2). Pure and decimal-only —
/// no float anywhere; rounding is presentation-only, applied once.
/// </summary>
public static class MetricCalculator
{
    public sealed record Ratios(
        decimal? CtrPct,
        decimal? Cpc,
        decimal? Cpm,
        decimal? CvrPct,
        decimal? Cpa,
        decimal? Roas);

    public static Ratios Derive(AdditiveTotals totals) => new(
        CtrPct: totals.Impressions == 0
            ? null
            : totals.Clicks * 100m / totals.Impressions,
        Cpc: totals.Clicks == 0 ? null : totals.Spend / totals.Clicks,
        Cpm: totals.Impressions == 0
            ? null
            : totals.Spend * 1000m / totals.Impressions,
        CvrPct: totals.Clicks == 0
            ? null
            : totals.Conversions * 100m / totals.Clicks,
        Cpa: totals.Conversions == 0
            ? null
            : totals.Spend / totals.Conversions,
        Roas: totals.Spend == 0 ? null : totals.Revenue / totals.Spend);

    /// <summary>Raw (unformatted) value of one metric; null = undefined ratio.</summary>
    public static decimal? RawValue(AnalyticsMetric metric, AdditiveTotals totals)
    {
        var ratios = Derive(totals);
        return metric switch
        {
            AnalyticsMetric.Spend => totals.Spend,
            AnalyticsMetric.Impressions => totals.Impressions,
            AnalyticsMetric.Clicks => totals.Clicks,
            AnalyticsMetric.Conversions => totals.Conversions,
            AnalyticsMetric.Revenue => totals.Revenue,
            AnalyticsMetric.Ctr => ratios.CtrPct,
            AnalyticsMetric.Cpc => ratios.Cpc,
            AnalyticsMetric.Cpm => ratios.Cpm,
            AnalyticsMetric.Cvr => ratios.CvrPct,
            AnalyticsMetric.Cpa => ratios.Cpa,
            AnalyticsMetric.Roas => ratios.Roas,
            _ => null,
        };
    }

    /// <summary>
    /// Presentation value per design §2: money 2dp string,
    /// impressions/clicks JSON integers, conversions trimmed decimal
    /// string, ratios 4dp trimmed string, undefined ratio null.
    /// </summary>
    public static object? FormatValue(
        AnalyticsMetric metric, AdditiveTotals totals) => metric switch
        {
            AnalyticsMetric.Impressions => totals.Impressions,
            AnalyticsMetric.Clicks => totals.Clicks,
            AnalyticsMetric.Spend => FormatMoney(totals.Spend),
            AnalyticsMetric.Revenue => FormatMoney(totals.Revenue),
            AnalyticsMetric.Conversions => FormatTrimmed(totals.Conversions),
            AnalyticsMetric.Cpc or AnalyticsMetric.Cpm or AnalyticsMetric.Cpa =>
                RawValue(metric, totals) is { } money
                    ? FormatMoney(money)
                    : null,
            _ => FormatRatio(RawValue(metric, totals)),
        };

    public static string FormatMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero)
            .ToString("F2", CultureInfo.InvariantCulture);

    public static string? FormatRatio(decimal? value) =>
        value is null ? null : FormatTrimmed(
            Math.Round(value.Value, 4, MidpointRounding.AwayFromZero));

    /// <summary>Decimal string with trailing zeros trimmed ("1284", "12.5").</summary>
    public static string FormatTrimmed(decimal value)
    {
        var text = value.ToString("F4", CultureInfo.InvariantCulture)
            .TrimEnd('0').TrimEnd('.');
        return text is "-0" or "" ? "0" : text;
    }

    /// <summary>
    /// (current − previous)/|previous|×100, 2dp; null when previous
    /// is 0 or either side is an undefined ratio — no infinity, no
    /// fake 0% (design §3).
    /// </summary>
    public static decimal? ChangePct(decimal? current, decimal? previous)
    {
        if (current is null || previous is null || previous.Value == 0m)
        {
            return null;
        }

        return Math.Round(
            (current.Value - previous.Value) / Math.Abs(previous.Value) * 100m,
            2, MidpointRounding.AwayFromZero);
    }

    public static TotalsBlockDto ToBlock(AdditiveTotals totals)
    {
        var ratios = Derive(totals);
        return new TotalsBlockDto(
            FormatMoney(totals.Spend),
            totals.Impressions,
            totals.Clicks,
            FormatTrimmed(totals.Conversions),
            FormatMoney(totals.Revenue),
            FormatRatio(ratios.CtrPct),
            FormatRatio(ratios.Cpc) is null
                ? null
                : FormatMoney(ratios.Cpc!.Value),
            FormatRatio(ratios.Cpm) is null
                ? null
                : FormatMoney(ratios.Cpm!.Value),
            FormatRatio(ratios.CvrPct),
            FormatRatio(ratios.Cpa) is null
                ? null
                : FormatMoney(ratios.Cpa!.Value),
            FormatRatio(ratios.Roas));
    }

    public static ChannelTotalsDto ToChannelDto(
        Channel channel, AdditiveTotals totals)
    {
        var block = ToBlock(totals);
        return new ChannelTotalsDto(
            channel.ToString().ToLowerInvariant(),
            block.Spend, block.Impressions, block.Clicks,
            block.Conversions, block.Revenue, block.CtrPct, block.Cpc,
            block.Cpm, block.CvrPct, block.Cpa, block.Roas);
    }

    public static OverviewTotalsDto ToOverviewTotals(
        AdditiveTotals current, AdditiveTotals previous)
    {
        MetricChangeDto Change(AnalyticsMetric metric) => new(
            FormatValue(metric, current),
            FormatValue(metric, previous),
            ChangePct(
                RawValue(metric, current), RawValue(metric, previous)));

        return new OverviewTotalsDto(
            Change(AnalyticsMetric.Spend),
            Change(AnalyticsMetric.Impressions),
            Change(AnalyticsMetric.Clicks),
            Change(AnalyticsMetric.Conversions),
            Change(AnalyticsMetric.Revenue),
            Change(AnalyticsMetric.Ctr),
            Change(AnalyticsMetric.Cpc),
            Change(AnalyticsMetric.Cpm),
            Change(AnalyticsMetric.Cvr),
            Change(AnalyticsMetric.Cpa),
            Change(AnalyticsMetric.Roas));
    }

    /// <summary>
    /// Zero-fill every date in range (decision 2): missing days carry
    /// zero additive totals with hasData false; present rows keep
    /// their sums even when they total zero (paused campaign).
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, AdditiveTotals Totals, bool HasData)>
        ZeroFill(DateRange range, IEnumerable<DailyStoreRow> rows)
    {
        var byDate = rows.ToDictionary(r => r.Date, r => r.Totals);
        var result = new List<(DateOnly, AdditiveTotals, bool)>();
        for (var date = range.From; date <= range.To; date = date.AddDays(1))
        {
            result.Add(byDate.TryGetValue(date, out var totals)
                ? (date, totals, true)
                : (date, AdditiveTotals.Zero, false));
        }

        return result;
    }

    /// <summary>
    /// Campaign sort semantics (design §1), shared by the fake store
    /// in tests; the SQL store mirrors it with fixed fragments:
    /// null ratios last in BOTH directions, tie-break campaign id.
    /// </summary>
    public static IReadOnlyList<CampaignStoreRow> SortCampaigns(
        IEnumerable<CampaignStoreRow> rows,
        CampaignSortField field, bool descending)
    {
        var list = rows.ToList();
        list.Sort((a, b) =>
        {
            int compared;
            if (field == CampaignSortField.Name)
            {
                compared = string.Compare(
                    a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                if (descending)
                {
                    compared = -compared;
                }
            }
            else
            {
                var metric = field switch
                {
                    CampaignSortField.Spend => AnalyticsMetric.Spend,
                    CampaignSortField.Impressions => AnalyticsMetric.Impressions,
                    CampaignSortField.Clicks => AnalyticsMetric.Clicks,
                    CampaignSortField.Conversions => AnalyticsMetric.Conversions,
                    CampaignSortField.Revenue => AnalyticsMetric.Revenue,
                    CampaignSortField.Ctr => AnalyticsMetric.Ctr,
                    CampaignSortField.Cpc => AnalyticsMetric.Cpc,
                    CampaignSortField.Cpm => AnalyticsMetric.Cpm,
                    CampaignSortField.Cvr => AnalyticsMetric.Cvr,
                    CampaignSortField.Cpa => AnalyticsMetric.Cpa,
                    _ => AnalyticsMetric.Roas,
                };
                var valueA = RawValue(metric, a.Totals);
                var valueB = RawValue(metric, b.Totals);
                compared = (valueA, valueB) switch
                {
                    (null, null) => 0,
                    (null, _) => 1,   // nulls last, either direction
                    (_, null) => -1,
                    _ => descending
                        ? valueB!.Value.CompareTo(valueA!.Value)
                        : valueA!.Value.CompareTo(valueB!.Value),
                };
            }

            return compared != 0 ? compared : a.Id.CompareTo(b.Id);
        });
        return list;
    }
}
