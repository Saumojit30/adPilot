using AdPilot.Application.Anomalies;
using AdPilot.Domain;
using Xunit;

namespace AdPilot.UnitTests.Anomalies;

/// <summary>
/// T10 detector core (FR-5.1, ADR-007, design §2/§3): each rule at
/// seeded magnitudes with pinned severity, weekend/noise controls
/// silent at every sensitivity, paused zero-tail, warm-up, MAD=0
/// fallback, CTR-event single finding, decimal exactness.
/// </summary>
public sealed class AnomalyDetectorTests
{
    private static readonly DateOnly Start = new(2026, 10, 1);

    // 30 stable days (spend 420, CTR 0.018, conversions 25) with
    // mild deterministic variation so MAD > 0, then a mutated day.
    private static List<AnomalyDailyPoint> Series(
        Func<int, AnomalyDailyPoint, AnomalyDailyPoint>? mutate = null,
        int days = 31)
    {
        var points = new List<AnomalyDailyPoint>();
        for (var i = 0; i < days; i++)
        {
            var wobble = 1m + ((i % 5) - 2) * 0.01m;
            var point = new AnomalyDailyPoint(
                Start.AddDays(i),
                ReportingSpend: 420m * wobble,
                Impressions: 30_000,
                Clicks: (long)(540 * wobble),
                Conversions: 25m * wobble);
            points.Add(mutate?.Invoke(i, point) ?? point);
        }

        return points;
    }

    private static IReadOnlyList<AnomalyFinding> Evaluate(
        IReadOnlyList<AnomalyDailyPoint> series,
        Sensitivity sensitivity = Sensitivity.Medium) =>
        AnomalyDetector.Evaluate(
            series, sensitivity, Start, Start.AddDays(series.Count - 1));

    [Fact]
    public void Spend_triple_fires_high_with_explanation()
    {
        var series = Series((i, p) => i == 30
            ? p with { ReportingSpend = p.ReportingSpend * 3m }
            : p);
        var finding = Assert.Single(Evaluate(series));
        Assert.Equal(MetricName.Spend, finding.Metric);
        Assert.Equal(Severity.High, finding.Severity);
        Assert.Equal(Start.AddDays(30), finding.Date);
        Assert.Contains("times the 14-day median", finding.Explanation);
        Assert.True(finding.Score >= AnomalyDetector.ZGate(Sensitivity.Medium));
    }

    [Fact]
    public void Spend_double_fires_medium()
    {
        var series = Series((i, p) => i == 30
            ? p with { ReportingSpend = p.ReportingSpend * 2m }
            : p);
        var finding = Assert.Single(Evaluate(series));
        Assert.Equal(Severity.Medium, finding.Severity);
    }

    [Fact]
    public void Ctr_drop_to_40_percent_fires_high_exactly_once()
    {
        // Seeded CTR event shape: clicks/conversions/spend all 0.40x,
        // impressions held. Directional rules => one alert (design §2).
        var series = Series((i, p) => i == 30
            ? p with
            {
                Clicks = (long)(p.Clicks * 0.4m),
                Conversions = p.Conversions * 0.4m,
                ReportingSpend = p.ReportingSpend * 0.4m,
            }
            : p);
        var finding = Assert.Single(Evaluate(series));
        Assert.Equal(MetricName.Ctr, finding.Metric);
        Assert.Equal(Severity.High, finding.Severity);
    }

    [Fact]
    public void Conversions_to_zero_while_spend_continues_fires_high()
    {
        var series = Series((i, p) => i == 30
            ? p with { Conversions = 0m }
            : p);
        var finding = Assert.Single(Evaluate(series));
        Assert.Equal(MetricName.Conversions, finding.Metric);
        Assert.Equal(Severity.High, finding.Severity);
        Assert.Contains("while spend continued", finding.Explanation);
    }

    [Theory]
    [InlineData(Sensitivity.Low)]
    [InlineData(Sensitivity.Medium)]
    [InlineData(Sensitivity.High)]
    public void Weekend_dip_and_noise_never_fire(Sensitivity sensitivity)
    {
        // -20% weekend spend/conversions and a +10% noise day.
        var series = Series((i, p) => i switch
        {
            28 or 29 => p with
            {
                ReportingSpend = p.ReportingSpend * 0.8m,
                Conversions = p.Conversions * 0.8m,
                Clicks = (long)(p.Clicks * 0.8m),
            },
            30 => p with { ReportingSpend = p.ReportingSpend * 1.1m },
            _ => p,
        });
        Assert.Empty(Evaluate(series, sensitivity));
    }

    [Fact]
    public void Paused_zero_tail_is_silent()
    {
        var series = Series((i, p) => i >= 17
            ? new AnomalyDailyPoint(p.Date, 0m, 0, 0, 0m)
            : p);
        Assert.Empty(Evaluate(series));
    }

    [Fact]
    public void Warm_up_under_10_baseline_days_is_silent()
    {
        var series = Series(
            (i, p) => i == 9
                ? p with { ReportingSpend = p.ReportingSpend * 3m }
                : p,
            days: 10);
        Assert.Empty(Evaluate(series));
    }

    [Fact]
    public void Flat_baseline_spike_fires_via_mad_zero_fallback()
    {
        var points = new List<AnomalyDailyPoint>();
        for (var i = 0; i < 31; i++)
        {
            points.Add(new AnomalyDailyPoint(
                Start.AddDays(i),
                i == 30 ? 1260m : 420m, 30_000, 540, 25m));
        }

        var finding = Assert.Single(Evaluate(points));
        Assert.Equal(Severity.High, finding.Severity);
        // Stored score = relative deviation x10 (ratio 3 -> 20).
        Assert.Equal(20m, finding.Score);
        Assert.Equal(420m, finding.Expected);
    }

    [Fact]
    public void Flat_baseline_normal_day_does_not_fire()
    {
        var points = new List<AnomalyDailyPoint>();
        for (var i = 0; i < 31; i++)
        {
            points.Add(new AnomalyDailyPoint(
                Start.AddDays(i), 420m, 30_000, 540, 25m));
        }

        Assert.Empty(Evaluate(points));
    }

    [Fact]
    public void Minimum_volume_guards_block_tiny_campaigns()
    {
        // Median spend 40 < 50 guard: even x3 stays silent.
        var points = new List<AnomalyDailyPoint>();
        for (var i = 0; i < 31; i++)
        {
            points.Add(new AnomalyDailyPoint(
                Start.AddDays(i),
                i == 30 ? 120m : 40m, 30_000, 540, 25m));
        }

        Assert.Empty(Evaluate(points));
    }

    [Fact]
    public void Sensitivity_scales_only_the_z_gate()
    {
        Assert.Equal(5.0m, AnomalyDetector.ZGate(Sensitivity.Low));
        Assert.Equal(3.5m, AnomalyDetector.ZGate(Sensitivity.Medium));
        Assert.Equal(2.5m, AnomalyDetector.ZGate(Sensitivity.High));
    }

    [Fact]
    public void Median_is_decimal_exact()
    {
        Assert.Equal(2.5m, AnomalyDetector.Median([1m, 2m, 3m, 4m]));
        Assert.Equal(0.018m, AnomalyDetector.Median([0.017m, 0.019m]));
        Assert.Equal(3m, AnomalyDetector.Median([5m, 1m, 3m]));
    }

    [Fact]
    public void Ctr_undefined_on_zero_impressions_never_alerts_as_zero()
    {
        var series = Series((i, p) => i == 30
            ? p with { Impressions = 0, Clicks = 0 }
            : p);
        Assert.Empty(Evaluate(series));
    }
}
