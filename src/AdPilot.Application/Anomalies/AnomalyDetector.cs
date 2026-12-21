using System.Globalization;
using AdPilot.Domain;

namespace AdPilot.Application.Anomalies;

// T10 detector core (FR-5.1/5.2, ADR-007, design §2/§3): pure,
// decimal-only, no I/O, no clock. Three directional rules — spend
// spike up, CTR drop, conversions collapse — each gated by BOTH a
// relative-deviation band and a robust z-score against the trailing
// 14-day median/MAD baseline excluding the evaluated day. Directional
// so one root cause alerts once: the seeded CTR event mechanically
// drops spend/conversions to 0.40x, and neither the spend-up rule
// nor the conversions <=0.35x gate fires on it. Sensitivity scales
// only the z gate; relative gates are fixed, so a -20% weekend dip
// can never alert at any sensitivity.

/// <summary>One campaign-day as the detector sees it (reporting spend).</summary>
public sealed record AnomalyDailyPoint(
    DateOnly Date,
    decimal ReportingSpend,
    long Impressions,
    long Clicks,
    decimal Conversions)
{
    /// <summary>CTR as decimal division; undefined (null) on 0 impressions.</summary>
    public decimal? Ctr => Impressions == 0
        ? null
        : Clicks / (decimal)Impressions;
}

/// <summary>One detector finding, pre-rounding (storage rounds once).</summary>
public sealed record AnomalyFinding(
    MetricName Metric,
    DateOnly Date,
    decimal Observed,
    decimal Expected,
    decimal Score,
    Severity Severity,
    string Explanation);

public static class AnomalyDetector
{
    public const int BaselineDays = 14;
    public const int MinimumBaselineDays = 10;

    // Relative gates (design §2): Medium / High bands. Low is
    // reserved in the enum and deliberately unused in v1.
    private const decimal SpendMediumRatio = 1.8m;
    private const decimal SpendHighRatio = 2.5m;
    private const decimal CtrMediumRatio = 0.60m;
    private const decimal CtrHighRatio = 0.45m;
    private const decimal ConversionsMediumRatio = 0.35m;
    private const decimal ConversionsHighRatio = 0.20m;

    // Minimum-volume guards on baseline medians (design §2).
    private const decimal MinimumMedianSpend = 50m;
    private const decimal MinimumMedianImpressions = 1000m;
    private const long MinimumDayImpressions = 500;
    private const decimal MinimumMedianConversions = 5m;

    // MAD=0 fallback minimum absolute deltas (design §3).
    private const decimal FlatSpendDelta = 100m;
    private const decimal FlatCtrDelta = 0.005m;
    private const decimal FlatConversionsDelta = 5m;

    /// <summary>Robust-z gate per org sensitivity (FR-5.4, decision 1).</summary>
    public static decimal ZGate(Sensitivity sensitivity) => sensitivity switch
    {
        Sensitivity.Low => 5.0m,
        Sensitivity.High => 2.5m,
        _ => 3.5m,
    };

    /// <summary>
    /// Evaluates every date in [from, to] present in the series.
    /// Series may extend before <paramref name="from"/> to supply
    /// baselines; dates outside the window are never evaluated.
    /// </summary>
    public static IReadOnlyList<AnomalyFinding> Evaluate(
        IReadOnlyList<AnomalyDailyPoint> series,
        Sensitivity sensitivity,
        DateOnly from,
        DateOnly to)
    {
        var byDate = series.ToDictionary(p => p.Date);
        var findings = new List<AnomalyFinding>();
        foreach (var point in series
                     .Where(p => p.Date >= from && p.Date <= to)
                     .OrderBy(p => p.Date))
        {
            var baseline = BaselinePoints(byDate, point.Date);
            if (baseline.Count < MinimumBaselineDays)
            {
                continue;
            }

            AddIfFires(findings, SpendRule(point, baseline, sensitivity));
            AddIfFires(findings, CtrRule(point, baseline, sensitivity));
            AddIfFires(findings, ConversionsRule(point, baseline, sensitivity));
        }

        return findings;
    }

    private static void AddIfFires(
        List<AnomalyFinding> findings, AnomalyFinding? finding)
    {
        if (finding is not null)
        {
            findings.Add(finding);
        }
    }

    private static List<AnomalyDailyPoint> BaselinePoints(
        IReadOnlyDictionary<DateOnly, AnomalyDailyPoint> byDate, DateOnly day)
    {
        // A missing day is absent data, not zero (T7 hasData semantics).
        var points = new List<AnomalyDailyPoint>(BaselineDays);
        for (var offset = BaselineDays; offset >= 1; offset--)
        {
            if (byDate.TryGetValue(day.AddDays(-offset), out var point))
            {
                points.Add(point);
            }
        }

        return points;
    }

    private static AnomalyFinding? SpendRule(
        AnomalyDailyPoint point,
        IReadOnlyList<AnomalyDailyPoint> baseline,
        Sensitivity sensitivity)
    {
        var values = baseline.Select(p => p.ReportingSpend).ToList();
        var median = Median(values);
        if (median < MinimumMedianSpend || median <= 0m)
        {
            return null;
        }

        var ratio = point.ReportingSpend / median;
        var severity = ratio >= SpendHighRatio ? Severity.High
            : ratio >= SpendMediumRatio ? Severity.Medium
            : (Severity?)null;
        if (severity is null)
        {
            return null;
        }

        var score = Score(
            point.ReportingSpend, median, values, sensitivity,
            flatDeltaOk: point.ReportingSpend - median >= FlatSpendDelta,
            ratio);
        if (score is null)
        {
            return null;
        }

        return new AnomalyFinding(
            MetricName.Spend, point.Date,
            point.ReportingSpend, median, score.Value, severity.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Spend was {ratio:0.0} times the 14-day median of " +
                $"{median:0.00} (robust score {score.Value:0.0})."));
    }

    private static AnomalyFinding? CtrRule(
        AnomalyDailyPoint point,
        IReadOnlyList<AnomalyDailyPoint> baseline,
        Sensitivity sensitivity)
    {
        if (point.Ctr is not { } observed
            || point.Impressions < MinimumDayImpressions)
        {
            return null;
        }

        var medianImpressions = Median(
            baseline.Select(p => (decimal)p.Impressions).ToList());
        if (medianImpressions < MinimumMedianImpressions)
        {
            return null;
        }

        var values = baseline
            .Where(p => p.Ctr is not null)
            .Select(p => p.Ctr!.Value)
            .ToList();
        if (values.Count < MinimumBaselineDays)
        {
            return null;
        }

        var median = Median(values);
        if (median <= 0m)
        {
            return null;
        }

        var ratio = observed / median;
        var severity = ratio <= CtrHighRatio ? Severity.High
            : ratio <= CtrMediumRatio ? Severity.Medium
            : (Severity?)null;
        if (severity is null)
        {
            return null;
        }

        var score = Score(
            observed, median, values, sensitivity,
            flatDeltaOk: observed <= median - FlatCtrDelta,
            ratio);
        if (score is null)
        {
            return null;
        }

        return new AnomalyFinding(
            MetricName.Ctr, point.Date,
            observed, median, score.Value, severity.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"CTR fell to {ratio:0.00} times the 14-day median of " +
                $"{median:0.0000} (robust score {score.Value:0.0})."));
    }

    private static AnomalyFinding? ConversionsRule(
        AnomalyDailyPoint point,
        IReadOnlyList<AnomalyDailyPoint> baseline,
        Sensitivity sensitivity)
    {
        // "While spend continues": a paused campaign's zero
        // conversions with zero spend never alerts (design §2).
        if (point.ReportingSpend <= 0m)
        {
            return null;
        }

        var values = baseline.Select(p => p.Conversions).ToList();
        var median = Median(values);
        if (median < MinimumMedianConversions || median <= 0m)
        {
            return null;
        }

        var ratio = point.Conversions / median;
        var severity = ratio <= ConversionsHighRatio ? Severity.High
            : ratio <= ConversionsMediumRatio ? Severity.Medium
            : (Severity?)null;
        if (severity is null)
        {
            return null;
        }

        var score = Score(
            point.Conversions, median, values, sensitivity,
            flatDeltaOk: point.Conversions <= median - FlatConversionsDelta,
            ratio);
        if (score is null)
        {
            return null;
        }

        var observedText = point.Conversions == 0m
            ? "0"
            : point.Conversions.ToString("0.00", CultureInfo.InvariantCulture);
        return new AnomalyFinding(
            MetricName.Conversions, point.Date,
            point.Conversions, median, score.Value, severity.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Conversions fell to {observedText} against a 14-day " +
                $"median of {median:0.00} while spend continued " +
                $"(robust score {score.Value:0.0})."));
    }

    /// <summary>
    /// Robust z = 0.6745 * |observed - median| / MAD, decimal
    /// throughout. Returns the score when the z gate passes, else
    /// null. MAD = 0 (flat series): z is undefined, so the relative
    /// gate (already passed by the caller) plus the minimum absolute
    /// delta decide, and the stored score is the relative deviation
    /// x10 capped at 9999 — documented and deterministic (design §3).
    /// </summary>
    private static decimal? Score(
        decimal observed,
        decimal median,
        IReadOnlyList<decimal> baselineValues,
        Sensitivity sensitivity,
        bool flatDeltaOk,
        decimal ratio)
    {
        var mad = Median(baselineValues
            .Select(v => Math.Abs(v - median)).ToList());
        if (mad == 0m)
        {
            if (!flatDeltaOk)
            {
                return null;
            }

            var deviation = Math.Abs(ratio - 1m);
            return Math.Min(deviation * 10m, 9999m);
        }

        var z = 0.6745m * Math.Abs(observed - median) / mad;
        return z >= ZGate(sensitivity) ? z : null;
    }

    /// <summary>Decimal median; even count is the mean of the middle two.</summary>
    public static decimal Median(IReadOnlyList<decimal> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2m;
    }
}
