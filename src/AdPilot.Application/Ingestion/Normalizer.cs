using System.Globalization;
using System.Text.Json;
using AdPilot.Application.Connectors;
using AdPilot.Domain;

namespace AdPilot.Application.Ingestion;

// T6 normalizer (FR-3.2, design §2): pure per-channel functions from
// platform-native payloads to canonical values. No I/O, no clock, no
// tenant knowledge — golden-value tests pin every conversion. Money
// is decimal end to end; ratios are never stored (data-model rule).

/// <summary>One campaign-day in canonical units, before FX stamping.</summary>
public sealed record CanonicalMetric(
    string ExternalCampaignId,
    DateOnly Date,
    decimal Spend,
    string Currency,
    long Impressions,
    long Clicks,
    decimal Conversions,
    decimal ConversionValue);

/// <summary>
/// Platform data violated the schema's own rules (design §6). The run
/// fails visibly; rows are never clamped or silently skipped.
/// </summary>
public sealed class DataQualityException(string message) : Exception(message);

public static class MetricNormalizer
{
    /// <summary>Meta purchase action type (design §2).</summary>
    public const string MetaPurchaseAction =
        "offsite_conversion.fb_pixel_purchase";

    private static readonly JsonSerializerOptions JsonOptions = new();

    public static CanonicalMetric Normalize(RawDailyMetric raw)
    {
        try
        {
            return raw.Channel switch
            {
                Channel.Google => FromGoogle(raw),
                Channel.Meta => FromMeta(raw),
                Channel.Amazon => FromAmazon(raw),
                _ => throw new DataQualityException(
                    $"Unknown channel {raw.Channel}."),
            };
        }
        catch (JsonException ex)
        {
            throw new DataQualityException(
                $"Unparseable {raw.Channel} payload for campaign " +
                $"{raw.ExternalCampaignId} on {raw.Date:yyyy-MM-dd}: {ex.Message}");
        }
    }

    private static CanonicalMetric FromGoogle(RawDailyMetric raw)
    {
        var payload = JsonSerializer.Deserialize<GoogleDailyMetricPayload>(
            raw.PayloadJson, JsonOptions)
            ?? throw new DataQualityException("Empty Google payload.");
        return Canonical(
            raw,
            // US-3 verbatim: cost_micros / 1,000,000, exact in decimal.
            payload.CostMicros / 1_000_000m,
            payload.Currency,
            payload.Impressions,
            payload.Clicks,
            payload.Conversions,
            payload.ConversionsValue);
    }

    private static CanonicalMetric FromMeta(RawDailyMetric raw)
    {
        var payload = JsonSerializer.Deserialize<MetaDailyMetricPayload>(
            raw.PayloadJson, JsonOptions)
            ?? throw new DataQualityException("Empty Meta payload.");
        return Canonical(
            raw,
            ParseInvariant(payload.Spend, "spend", raw),
            payload.Currency,
            payload.Impressions,
            payload.Clicks,
            // Purchase action only; missing = 0 (real Meta omits zero
            // actions). Extra action types are ignored, never summed —
            // summing all actions is the classic Meta double-count.
            ExtractPurchase(payload.Actions, raw),
            ExtractPurchase(payload.ActionValues, raw));
    }

    private static CanonicalMetric FromAmazon(RawDailyMetric raw)
    {
        var payload = JsonSerializer.Deserialize<AmazonDailyMetricPayload>(
            raw.PayloadJson, JsonOptions)
            ?? throw new DataQualityException("Empty Amazon payload.");
        return Canonical(
            raw,
            payload.CostCents / 100m,
            payload.Currency,
            payload.Impressions,
            payload.Clicks,
            payload.Purchases,
            payload.AttributedSales);
    }

    private static decimal ExtractPurchase(
        IReadOnlyList<MetaAction>? actions, RawDailyMetric raw)
    {
        var purchase = actions?.FirstOrDefault(a =>
            string.Equals(a.ActionType, MetaPurchaseAction, StringComparison.Ordinal));
        return purchase is null
            ? 0m
            : ParseInvariant(purchase.Value, MetaPurchaseAction, raw);
    }

    private static decimal ParseInvariant(
        string value, string field, RawDailyMetric raw)
    {
        // Invariant culture only: a locale-formatted string must fail,
        // not misparse (design §2). NumberStyles.Number rejects
        // exponents/currency symbols the platform never sends.
        if (value.Contains(',')
            || !decimal.TryParse(
                value, NumberStyles.Number, CultureInfo.InvariantCulture,
                out var parsed))
        {
            throw new DataQualityException(
                $"Meta {field} value '{value}' for campaign " +
                $"{raw.ExternalCampaignId} on {raw.Date:yyyy-MM-dd} " +
                "is not an invariant decimal.");
        }

        return parsed;
    }

    private static CanonicalMetric Canonical(
        RawDailyMetric raw, decimal spend, string currency,
        long impressions, long clicks, decimal conversions,
        decimal conversionValue)
    {
        // Guard on unrounded values: -1 micro must fail, not round
        // to a clean-looking zero.
        Validate(new CanonicalMetric(
            raw.ExternalCampaignId, raw.Date, spend, currency,
            impressions, clicks, conversions, conversionValue));
        return new CanonicalMetric(
            raw.ExternalCampaignId,
            raw.Date,
            RoundMoney(spend),
            currency,
            impressions,
            clicks,
            RoundMoney(conversions),
            RoundMoney(conversionValue));
    }

    /// <summary>
    /// Single rounding rule at the canonical boundary: decimal(18,4)
    /// storage, MidpointRounding.AwayFromZero (design §2).
    /// </summary>
    public static decimal RoundMoney(decimal value) =>
        decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Data-quality guards (design §6): the schema's own rules.
    /// Violation fails the run; CTR/CVR/ROAS plausibility is NOT
    /// guarded — anomalies must ingest cleanly for T10.
    /// </summary>
    public static void Validate(CanonicalMetric metric)
    {
        string? violation =
            metric.Spend < 0 ? "spend < 0"
            : metric.Impressions < 0 ? "impressions < 0"
            : metric.Clicks < 0 ? "clicks < 0"
            : metric.Clicks > metric.Impressions ? "clicks > impressions"
            : metric.Conversions < 0 ? "conversions < 0"
            : metric.ConversionValue < 0 ? "conversion value < 0"
            : string.IsNullOrWhiteSpace(metric.Currency) ? "missing currency"
            : null;
        if (violation is not null)
        {
            throw new DataQualityException(
                $"Data quality violation ({violation}) for campaign " +
                $"{metric.ExternalCampaignId} on {metric.Date:yyyy-MM-dd}.");
        }
    }
}
