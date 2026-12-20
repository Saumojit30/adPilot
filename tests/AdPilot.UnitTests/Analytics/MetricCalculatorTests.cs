using AdPilot.Application.Analytics;
using AdPilot.Domain;
using Xunit;

namespace AdPilot.UnitTests.Analytics;

/// <summary>
/// T7 metric definitions pinned (design §3): ratios from summed
/// values only, div-zero null (decision 1), changePct null rules,
/// zero-fill + hasData (decision 2), decimal-string formatting,
/// null-ratios-last campaign sort. Golden values hand-computed.
/// </summary>
public sealed class MetricCalculatorTests
{
    // Spend 1000, impressions 10000, clicks 250, conversions 25,
    // revenue 3500 -> ctr 2.5%, cpc 4, cpm 100, cvr 10%, cpa 40, roas 3.5.
    private static readonly AdditiveTotals Golden =
        new(1000m, 10000, 250, 25m, 3500m);

    [Fact]
    public void Ratios_derived_from_sums()
    {
        var ratios = MetricCalculator.Derive(Golden);
        Assert.Equal(2.5m, ratios.CtrPct);
        Assert.Equal(4m, ratios.Cpc);
        Assert.Equal(100m, ratios.Cpm);
        Assert.Equal(10m, ratios.CvrPct);
        Assert.Equal(40m, ratios.Cpa);
        Assert.Equal(3.5m, ratios.Roas);
    }

    [Fact]
    public void Ratios_are_not_averages_of_daily_ratios()
    {
        // Day A: 100 clicks / 1000 impressions (10% CTR).
        // Day B: 10 clicks / 10000 impressions (0.1% CTR).
        // Averaged CTR would be 5.05%; summed CTR is 110/11000 = 1%.
        var summed = new AdditiveTotals(0m, 1000, 100, 0m, 0m)
            .Plus(new AdditiveTotals(0m, 10000, 10, 0m, 0m));
        Assert.Equal(1m, MetricCalculator.Derive(summed).CtrPct);
    }

    [Fact]
    public void Division_by_zero_ratios_are_null_not_zero()
    {
        var ratios = MetricCalculator.Derive(AdditiveTotals.Zero);
        Assert.Null(ratios.CtrPct);
        Assert.Null(ratios.Cpc);
        Assert.Null(ratios.Cpm);
        Assert.Null(ratios.CvrPct);
        Assert.Null(ratios.Cpa);
        Assert.Null(ratios.Roas);

        // Zero conversions with real spend: CPA undefined, ROAS 0 is real.
        var noConversions = MetricCalculator.Derive(
            new AdditiveTotals(500m, 1000, 50, 0m, 0m));
        Assert.Null(noConversions.Cpa);
        Assert.Equal(0m, noConversions.Roas);
        Assert.Equal(0m, noConversions.CvrPct);
    }

    [Theory]
    [InlineData(110, 100, 10)]
    [InlineData(90, 100, -10)]
    [InlineData(100, 100, 0)]
    [InlineData(50, -100, 150)] // |previous| denominator
    public void ChangePct_computes(decimal current, decimal previous, decimal expected) =>
        Assert.Equal(expected, MetricCalculator.ChangePct(current, previous));

    [Fact]
    public void ChangePct_null_when_previous_zero_or_undefined()
    {
        Assert.Null(MetricCalculator.ChangePct(100m, 0m));
        Assert.Null(MetricCalculator.ChangePct(100m, null));
        Assert.Null(MetricCalculator.ChangePct(null, 100m));
        Assert.Null(MetricCalculator.ChangePct(null, null));
    }

    [Fact]
    public void Formatting_money_conversions_ratios()
    {
        var block = MetricCalculator.ToBlock(
            new AdditiveTotals(412350.005m, 10000, 250, 1284.5000m, 3500m));
        Assert.Equal("412350.01", block.Spend); // 2dp AwayFromZero
        Assert.Equal("1284.5", block.Conversions); // trimmed
        Assert.Equal("3500.00", block.Revenue);
        Assert.Equal("2.5", block.CtrPct); // percent, 4dp trimmed
        Assert.Equal("3.5", MetricCalculator.ToBlock(Golden).Roas);
        Assert.Equal("40.00", MetricCalculator.ToBlock(Golden).Cpa);
        Assert.Equal("0", MetricCalculator.FormatTrimmed(0m));
        Assert.Equal("1284", MetricCalculator.FormatTrimmed(1284.0000m));
    }

    [Fact]
    public void Overview_totals_carry_value_previous_change()
    {
        var totals = MetricCalculator.ToOverviewTotals(
            Golden, new AdditiveTotals(800m, 10000, 200, 20m, 2800m));
        Assert.Equal("1000.00", totals.Spend.Value);
        Assert.Equal("800.00", totals.Spend.Previous);
        Assert.Equal(25m, totals.Spend.ChangePct);
        Assert.Equal(10000L, totals.Impressions.Value);
        Assert.Equal(0m, totals.Impressions.ChangePct);
        // ROAS 3.5 vs 3.5: no change.
        Assert.Equal(0m, totals.Roas.ChangePct);
    }

    [Fact]
    public void ZeroFill_marks_missing_days_hasData_false()
    {
        var range = new DateRange(
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 4));
        var rows = new[]
        {
            new DailyStoreRow(new DateOnly(2026, 12, 2), Golden),
            // Present but zero (paused campaign): hasData stays true.
            new DailyStoreRow(new DateOnly(2026, 12, 4), AdditiveTotals.Zero),
        };
        var filled = MetricCalculator.ZeroFill(range, rows);
        Assert.Equal(4, filled.Count);
        Assert.False(filled[0].HasData);
        Assert.Equal(AdditiveTotals.Zero, filled[0].Totals);
        Assert.True(filled[1].HasData);
        Assert.False(filled[2].HasData);
        Assert.True(filled[3].HasData);
    }

    [Fact]
    public void Previous_range_is_equal_length_immediately_before()
    {
        var range = new DateRange(
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 7));
        var previous = range.Previous();
        Assert.Equal(new DateOnly(2026, 11, 24), previous.From);
        Assert.Equal(new DateOnly(2026, 11, 30), previous.To);
    }

    [Fact]
    public void Campaign_sort_null_ratios_last_both_directions()
    {
        CampaignStoreRow Row(string name, decimal spend, decimal conversions) => new(
            Guid.NewGuid(), name, Channel.Meta, CampaignStatus.Active,
            Guid.NewGuid(), "Meta account",
            new AdditiveTotals(spend, 1000, 100, conversions, 0m), true);

        var cheap = Row("Cheap", 100m, 10m);      // CPA 10
        var pricey = Row("Pricey", 1000m, 10m);   // CPA 100
        var undefined = Row("Undefined", 500m, 0m); // CPA null

        var desc = MetricCalculator.SortCampaigns(
            [cheap, undefined, pricey], CampaignSortField.Cpa, descending: true);
        Assert.Equal(
            ["Pricey", "Cheap", "Undefined"], desc.Select(r => r.Name));

        var asc = MetricCalculator.SortCampaigns(
            [cheap, undefined, pricey], CampaignSortField.Cpa, descending: false);
        Assert.Equal(
            ["Cheap", "Pricey", "Undefined"], asc.Select(r => r.Name));
    }

    [Fact]
    public void Default_range_is_last_30_days_ending_yesterday_utc()
    {
        var clock = new FakeClock(
            new DateTimeOffset(2026, 12, 20, 23, 30, 0, TimeSpan.Zero));
        var errors = new Dictionary<string, string[]>();
        Assert.True(AnalyticsQueryParsing.TryParseRange(
            null, null, clock, out var range, errors));
        Assert.Equal(new DateOnly(2026, 12, 19), range.To);
        Assert.Equal(new DateOnly(2026, 11, 20), range.From);
        Assert.Equal(30, range.Days);
    }

    [Theory]
    [InlineData("2026-12-01", null)]                    // one-sided
    [InlineData(null, "2026-12-01")]                    // one-sided
    [InlineData("2026-12-07", "2026-12-01")]            // from after to
    [InlineData("2025-01-01", "2026-12-31")]            // > 366 days
    [InlineData("01/12/2026", "2026-12-07")]            // bad format
    public void Invalid_ranges_rejected(string? from, string? to)
    {
        var errors = new Dictionary<string, string[]>();
        Assert.False(AnalyticsQueryParsing.TryParseRange(
            from, to, TimeProvider.System, out _, errors));
        Assert.NotEmpty(errors);
    }
}
