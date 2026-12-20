using System.Security.Cryptography;
using System.Text;
using AdPilot.Domain;

namespace AdPilot.Infrastructure.Connectors;

// T5 deterministic mock-data generator (FR-2.3, design §4). Binding
// rules: SHA-256 seed derivation (never string.GetHashCode, which is
// randomized per process), own PRNG with known-answer tests (not
// System.Random), no wall clock (window end is a parameter), integer/
// decimal arithmetic for money. Same inputs -> byte-identical output
// on any machine; GeneratorVersion in the seed string makes deliberate
// data changes explicit.

/// <summary>SplitMix64 PRNG; sequence pinned by known-answer tests.</summary>
public sealed class SplitMix64(ulong seed)
{
    private ulong _state = seed;

    public ulong NextUInt64()
    {
        _state += 0x9E3779B97F4A7C15UL;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Integer in [0, bound) via modulo of the raw output.</summary>
    public int NextInt(int bound) => (int)(NextUInt64() % (ulong)bound);
}

/// <summary>One generated campaign-day in canonical internal units.</summary>
public sealed record GeneratedDay(
    int CampaignIndex,
    DateOnly Date,
    decimal Spend,
    long Impressions,
    long Clicks,
    decimal Conversions,
    decimal ConversionValue);

/// <summary>Campaign catalogue entry (stable per channel).</summary>
public sealed record GeneratedCampaign(
    string ExternalCampaignId,
    string Name,
    CampaignStatus Status,
    decimal DailyBudget);

public static class DeterministicGenerator
{
    public const int GeneratorVersion = 1;
    public const int CampaignsPerAccount = 6;
    public const int HistoryDays = 60;

    private sealed record CampaignShape(
        string Name, decimal BaseSpend, decimal Cpc, decimal Ctr,
        decimal Cvr, decimal Roas);

    private static readonly IReadOnlyDictionary<Channel, CampaignShape[]> Catalogue =
        new Dictionary<Channel, CampaignShape[]>
        {
            [Channel.Google] =
            [
                new("Brand Search", 420m, 1.40m, 0.085m, 0.110m, 4.2m),
                new("Generic Search", 680m, 2.10m, 0.045m, 0.070m, 3.1m),
                new("Competitor Search", 260m, 2.60m, 0.030m, 0.050m, 2.4m),
                new("Display Remarketing", 180m, 0.65m, 0.012m, 0.040m, 2.8m),
                new("YouTube Video", 320m, 0.45m, 0.008m, 0.015m, 1.6m),
                new("Performance Max", 500m, 1.80m, 0.035m, 0.065m, 3.4m),
            ],
            [Channel.Meta] =
            [
                new("Prospecting", 540m, 0.95m, 0.018m, 0.045m, 2.9m),
                new("Retargeting", 210m, 0.70m, 0.028m, 0.090m, 4.6m),
                new("Lookalike", 380m, 1.05m, 0.015m, 0.038m, 2.5m),
                new("Catalog Sales", 450m, 0.85m, 0.022m, 0.055m, 3.3m),
                new("Lead Generation", 240m, 1.60m, 0.020m, 0.080m, 2.1m),
                new("Advantage+ Sales", 600m, 0.90m, 0.017m, 0.042m, 3.0m),
            ],
            [Channel.Amazon] =
            [
                new("Sponsored Products", 390m, 1.15m, 0.006m, 0.120m, 3.8m),
                new("Sponsored Brands", 220m, 1.45m, 0.004m, 0.070m, 2.6m),
                new("Sponsored Display", 160m, 0.80m, 0.003m, 0.050m, 2.2m),
                new("Sponsored TV", 300m, 0.55m, 0.002m, 0.020m, 1.4m),
                new("Stores Spotlight", 140m, 0.95m, 0.005m, 0.060m, 2.7m),
                new("DSP Prospecting", 340m, 0.60m, 0.0025m, 0.025m, 1.8m),
            ],
        };

    /// <summary>SHA-256 seed derivation (design §4); never GetHashCode.</summary>
    public static ulong DeriveSeed(Channel channel, string externalAccountId)
    {
        var canonical = $"{channel}|{externalAccountId}|{GeneratorVersion}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return BitConverter.ToUInt64(hash, 0);
    }

    public static IReadOnlyList<GeneratedCampaign> Campaigns(
        Channel channel, string externalAccountId)
    {
        var shapes = Catalogue[channel];
        return shapes.Select((shape, i) => new GeneratedCampaign(
            $"{externalAccountId}-campaign-{i + 1}",
            shape.Name,
            // One Paused campaign per account (design §4).
            i == shapes.Length - 1 ? CampaignStatus.Paused : CampaignStatus.Active,
            decimal.Round(shape.BaseSpend * 1.5m, 2))).ToList();
    }

    /// <summary>
    /// Full 60-day window ending at <paramref name="windowEnd"/>
    /// (inclusive), ordered by date then campaign. Day offsets in the
    /// anomaly schedule are 1-based from the window start.
    /// </summary>
    public static IReadOnlyList<GeneratedDay> Generate(
        Channel channel, string externalAccountId, DateOnly windowEnd,
        CancellationToken ct = default)
    {
        var shapes = Catalogue[channel];
        var rng = new SplitMix64(DeriveSeed(channel, externalAccountId));
        // Per-account scale 0.80–1.20 in fixed 0.01 steps.
        var accountScale = 0.80m + rng.NextInt(41) * 0.01m;
        var start = windowEnd.AddDays(-(HistoryDays - 1));
        var days = new List<GeneratedDay>(HistoryDays * shapes.Length);

        for (var campaign = 0; campaign < shapes.Length; campaign++)
        {
            var shape = shapes[campaign];
            for (var i = 0; i < HistoryDays; i++)
            {
                ct.ThrowIfCancellationRequested();
                var date = start.AddDays(i);
                var dayNumber = i + 1;
                // Noise ±10% in 0.1% steps from PRNG integers only.
                var noise = 0.90m + rng.NextInt(201) * 0.001m;
                var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? 0.80m
                    : 1.00m;
                var trend = 1m + i * 0.001m;
                var spend = shape.BaseSpend * accountScale * weekend * trend * noise;

                // Paused campaign: zero spend for the last 14 days.
                if (campaign == shapes.Length - 1 && i >= HistoryDays - 14)
                {
                    spend = 0m;
                }

                days.Add(Derive(shape, campaign, date, spend, externalAccountId, dayNumber));
            }
        }

        return days
            .OrderBy(d => d.Date)
            .ThenBy(d => d.CampaignIndex)
            .ToList();
    }

    private static GeneratedDay Derive(
        CampaignShape shape, int campaign, DateOnly date, decimal rawSpend,
        string externalAccountId, int dayNumber)
    {
        var spend = decimal.Round(rawSpend, 2);
        var clicks = spend == 0m ? 0 : (long)decimal.Round(spend / shape.Cpc);
        var impressions = clicks == 0 ? 0 : (long)decimal.Round(clicks / shape.Ctr);
        var conversions = decimal.Round(clicks * shape.Cvr, 2);
        var value = decimal.Round(spend * shape.Roas, 2);

        // Seeded anomalies (data-model; design §4), keyed to the seed
        // accounts' external ids — a user-connected account with any
        // other external id gets clean data.
        if (campaign == 0 && externalAccountId == "seed-org-a-google" && dayNumber == 52)
        {
            // Spend spike x3; derived metrics follow the tripled spend.
            spend = decimal.Round(spend * 3m, 2);
            clicks = (long)decimal.Round(spend / shape.Cpc);
            impressions = (long)decimal.Round(clicks / shape.Ctr);
            conversions = decimal.Round(clicks * shape.Cvr, 2);
            value = decimal.Round(spend * shape.Roas, 2);
        }
        else if (campaign == 0 && externalAccountId == "seed-org-a-meta" && dayNumber == 55)
        {
            // CTR drop 60%: impressions hold, clicks (and everything
            // downstream of clicks) fall to 40%.
            clicks = (long)decimal.Round(clicks * 0.4m);
            conversions = decimal.Round(conversions * 0.4m, 2);
            spend = decimal.Round(spend * 0.4m, 2);
            value = decimal.Round(value * 0.4m, 2);
        }
        else if (campaign == 0 && externalAccountId == "seed-org-b-amazon" && dayNumber == 57)
        {
            // Conversions to zero while spend continues.
            conversions = 0m;
            value = 0m;
        }
        else if (campaign == 0 && externalAccountId == "seed-org-c-google" && dayNumber == 50)
        {
            // Must-not-alert control: +10% noise day (Org C).
            spend = decimal.Round(spend * 1.1m, 2);
            clicks = (long)decimal.Round(spend / shape.Cpc);
            impressions = (long)decimal.Round(clicks / shape.Ctr);
            conversions = decimal.Round(clicks * shape.Cvr, 2);
            value = decimal.Round(spend * shape.Roas, 2);
        }

        return new GeneratedDay(
            campaign, date, spend, impressions, clicks, conversions, value);
    }
}
