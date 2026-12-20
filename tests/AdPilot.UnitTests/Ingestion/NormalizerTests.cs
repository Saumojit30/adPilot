using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Domain;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// T6 normalizer + FX golden values (FR-3.2/FR-3.4, design §2/§3/§6).
/// Pure functions, no database.
/// </summary>
public sealed class NormalizerTests
{
    private static readonly DateOnly Date = new(2026, 12, 1);

    private static RawDailyMetric Raw(Channel channel, string payload) =>
        new(channel, "ext-campaign-1", Date, payload);

    [Fact]
    public void Google_micros_become_spend_us3()
    {
        var metric = MetricNormalizer.Normalize(Raw(Channel.Google,
            """{"cost_micros":1500000,"impressions":1000,"clicks":50,"conversions":2.5,"conversions_value":120.75,"currency":"INR"}"""));
        Assert.Equal(1.5000m, metric.Spend);
        Assert.Equal("INR", metric.Currency);
        Assert.Equal(1000, metric.Impressions);
        Assert.Equal(50, metric.Clicks);
        Assert.Equal(2.5m, metric.Conversions);
        Assert.Equal(120.75m, metric.ConversionValue);
    }

    [Fact]
    public void Amazon_cents_become_spend()
    {
        var metric = MetricNormalizer.Normalize(Raw(Channel.Amazon,
            """{"cost":12345,"impressions":500,"clicks":10,"purchases":3,"attributed_sales":99.99,"currency":"USD"}"""));
        Assert.Equal(123.45m, metric.Spend);
        Assert.Equal(3m, metric.Conversions);
        Assert.Equal(99.99m, metric.ConversionValue);
    }

    [Fact]
    public void Meta_purchase_action_only_never_double_counts()
    {
        var metric = MetricNormalizer.Normalize(Raw(Channel.Meta,
            """
            {"spend":"42.50","impressions":2000,"clicks":40,
             "actions":[
               {"action_type":"link_click","value":"40"},
               {"action_type":"offsite_conversion.fb_pixel_purchase","value":"4.00"},
               {"action_type":"offsite_conversion.fb_pixel_add_to_cart","value":"9"}],
             "action_values":[
               {"action_type":"offsite_conversion.fb_pixel_purchase","value":"200.00"},
               {"action_type":"offsite_conversion.fb_pixel_add_to_cart","value":"50"}],
             "currency":"INR"}
            """));
        Assert.Equal(42.50m, metric.Spend);
        Assert.Equal(4m, metric.Conversions);
        Assert.Equal(200m, metric.ConversionValue);
    }

    [Fact]
    public void Meta_missing_purchase_action_is_zero()
    {
        var metric = MetricNormalizer.Normalize(Raw(Channel.Meta,
            """{"spend":"10.00","impressions":100,"clicks":5,"actions":[],"action_values":[],"currency":"USD"}"""));
        Assert.Equal(0m, metric.Conversions);
        Assert.Equal(0m, metric.ConversionValue);
    }

    [Fact]
    public void Meta_locale_formatted_spend_fails_not_misparses()
    {
        // "1.234,56" is a European decimal; invariant parsing must not
        // silently read it as 123456 or 1.234.
        var ex = Assert.Throws<DataQualityException>(() =>
            MetricNormalizer.Normalize(Raw(Channel.Meta,
                """{"spend":"1.234,56","impressions":100,"clicks":5,"actions":[],"action_values":[],"currency":"EUR"}""")));
        Assert.Contains("not an invariant decimal", ex.Message);
    }

    [Fact]
    public void Rounding_is_away_from_zero_at_four_places()
    {
        Assert.Equal(1.2346m, MetricNormalizer.RoundMoney(1.23455m));
        Assert.Equal(1.2345m, MetricNormalizer.RoundMoney(1.23454m));
        Assert.Equal(-1.2346m, MetricNormalizer.RoundMoney(-1.23455m));
    }

    [Theory]
    [InlineData("""{"cost_micros":-1,"impressions":10,"clicks":1,"conversions":0,"conversions_value":0,"currency":"USD"}""")]
    [InlineData("""{"cost_micros":100,"impressions":10,"clicks":11,"conversions":0,"conversions_value":0,"currency":"USD"}""")]
    [InlineData("""{"cost_micros":100,"impressions":10,"clicks":1,"conversions":-1,"conversions_value":0,"currency":"USD"}""")]
    public void Data_quality_violations_fail_visibly(string payload)
    {
        var ex = Assert.Throws<DataQualityException>(() =>
            MetricNormalizer.Normalize(Raw(Channel.Google, payload)));
        Assert.Contains("Data quality violation", ex.Message);
        Assert.Contains("ext-campaign-1", ex.Message);
    }

    [Fact]
    public void Fx_same_currency_is_exactly_one()
    {
        var fx = new StaticFxRateProvider();
        Assert.True(fx.TryGetRate("INR", "INR", Date, out var rate));
        Assert.Equal(1m, rate);
    }

    [Fact]
    public void Fx_seeded_pair_direction_is_reporting_per_original()
    {
        var fx = new StaticFxRateProvider();
        Assert.True(fx.TryGetRate("INR", "USD", Date, out var inrUsd));
        Assert.True(fx.TryGetRate("USD", "INR", Date, out var usdInr));
        // Reporting = spend × rate: 83.25 INR ≈ 1 USD.
        Assert.Equal(83.25m, usdInr);
        Assert.True(Math.Abs(83.25m * inrUsd - 1m) < 0.001m);
    }

    [Fact]
    public void Fx_missing_pair_is_not_silent_one()
    {
        var fx = new StaticFxRateProvider();
        Assert.False(fx.TryGetRate("EUR", "INR", Date, out _));
    }

    [Fact]
    public void Fx_config_override_merges_over_seed()
    {
        var fx = new StaticFxRateProvider(
            new Dictionary<(string, string), decimal>
            {
                [("EUR", "INR")] = 90.5m,
            });
        Assert.True(fx.TryGetRate("eur", "inr", Date, out var rate));
        Assert.Equal(90.5m, rate);
        Assert.True(fx.TryGetRate("USD", "INR", Date, out _));
    }
}
