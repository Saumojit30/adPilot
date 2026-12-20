using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using Xunit;

namespace AdPilot.UnitTests.Connectors;

/// <summary>
/// T5 deterministic generator (FR-2.3, design §4/§7): PRNG known
/// answers, seed stability, byte-identical output, golden hash,
/// seeded anomalies + controls, metric invariants.
/// </summary>
public sealed class GeneratorTests
{
    private static readonly DateOnly WindowEnd = new(2026, 12, 19);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void SplitMix64_known_answer_vectors()
    {
        var rng = new SplitMix64(0);
        Assert.Equal(0xE220A8397B1DCDAFUL, rng.NextUInt64());
        Assert.Equal(0x6E789E6AA1B965F4UL, rng.NextUInt64());
        Assert.Equal(0x6C45D188009454FUL, rng.NextUInt64());
    }

    [Fact]
    public void Seed_derivation_is_stable_and_account_specific()
    {
        Assert.Equal(
            DeterministicGenerator.DeriveSeed(Channel.Google, "seed-org-a-google"),
            DeterministicGenerator.DeriveSeed(Channel.Google, "seed-org-a-google"));
        Assert.NotEqual(
            DeterministicGenerator.DeriveSeed(Channel.Google, "seed-org-a-google"),
            DeterministicGenerator.DeriveSeed(Channel.Google, "seed-org-b-google"));
        Assert.NotEqual(
            DeterministicGenerator.DeriveSeed(Channel.Google, "seed-org-a-google"),
            DeterministicGenerator.DeriveSeed(Channel.Meta, "seed-org-a-google"));
    }

    [Fact]
    public void Same_seed_same_window_byte_identical()
    {
        var first = JsonSerializer.Serialize(DeterministicGenerator.Generate(
            Channel.Google, "seed-org-a-google", WindowEnd, Ct));
        var second = JsonSerializer.Serialize(DeterministicGenerator.Generate(
            Channel.Google, "seed-org-a-google", WindowEnd, Ct));
        Assert.Equal(first, second);

        var other = JsonSerializer.Serialize(DeterministicGenerator.Generate(
            Channel.Google, "seed-org-b-google", WindowEnd, Ct));
        Assert.NotEqual(first, other);
    }

    [Fact]
    public void Golden_hash_pinned_for_seed_account_window()
    {
        // Brittle by design (design §7): any generator change must
        // consciously update this hash — the review checkpoint.
        var json = JsonSerializer.Serialize(DeterministicGenerator.Generate(
            Channel.Google, "seed-org-a-google", WindowEnd, Ct));
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        Assert.Equal(GoldenHash, hash);
    }

    private const string GoldenHash =
        "bc1bf28402ab3b4f004ae8df7d095a351b0cb1421bdd087713eda169174a983d";

    [Fact]
    public void Shape_six_campaigns_sixty_days_one_paused()
    {
        var campaigns = DeterministicGenerator.Campaigns(
            Channel.Meta, "seed-org-a-meta");
        Assert.Equal(6, campaigns.Count);
        Assert.Equal("Prospecting", campaigns[0].Name);
        Assert.Single(campaigns, c => c.Status == CampaignStatus.Paused);

        var days = DeterministicGenerator.Generate(
            Channel.Meta, "seed-org-a-meta", WindowEnd, Ct);
        Assert.Equal(6 * 60, days.Count);
        Assert.Equal(WindowEnd.AddDays(-59), days.Min(d => d.Date));
        Assert.Equal(WindowEnd, days.Max(d => d.Date));
        // Paused campaign: zero spend in the last 14 days.
        Assert.All(
            days.Where(d => d.CampaignIndex == 5
                            && d.Date > WindowEnd.AddDays(-14)),
            d => Assert.Equal(0m, d.Spend));
    }

    [Fact]
    public void Metric_invariants_hold_everywhere()
    {
        foreach (var channel in Enum.GetValues<Channel>())
        {
            var days = DeterministicGenerator.Generate(
                channel, $"seed-org-a-{channel.ToString().ToLowerInvariant()}",
                WindowEnd, Ct);
            Assert.All(days, d =>
            {
                Assert.True(d.Spend >= 0);
                Assert.True(d.Impressions >= 0);
                Assert.True(d.Clicks >= 0);
                Assert.True(d.Conversions >= 0);
                Assert.True(d.Conversions <= d.Clicks);
                Assert.True(d.ConversionValue >= 0);
            });
        }
    }

    private static GeneratedDay Day(
        Channel channel, string externalId, int campaign, int dayNumber) =>
        DeterministicGenerator.Generate(channel, externalId, WindowEnd, Ct)
            .Single(d => d.CampaignIndex == campaign
                         && d.Date == WindowEnd.AddDays(-60 + dayNumber));

    [Fact]
    public void Seeded_anomaly_spend_spike_day_52_org_a_google()
    {
        var spike = Day(Channel.Google, "seed-org-a-google", 0, 52);
        var neighbours = new[]
        {
            Day(Channel.Google, "seed-org-a-google", 0, 50),
            Day(Channel.Google, "seed-org-a-google", 0, 51),
            Day(Channel.Google, "seed-org-a-google", 0, 53),
            Day(Channel.Google, "seed-org-a-google", 0, 54),
        };
        // Tripled spend stands far above neighbouring days even with
        // weekday/noise variation.
        Assert.All(neighbours, n => Assert.True(spike.Spend > n.Spend * 2m));
    }

    [Fact]
    public void Seeded_anomaly_ctr_drop_day_55_org_a_meta()
    {
        var drop = Day(Channel.Meta, "seed-org-a-meta", 0, 55);
        var before = Day(Channel.Meta, "seed-org-a-meta", 0, 54);
        var after = Day(Channel.Meta, "seed-org-a-meta", 0, 56);
        var ctr = (decimal)drop.Clicks / drop.Impressions;
        var ctrBefore = (decimal)before.Clicks / before.Impressions;
        var ctrAfter = (decimal)after.Clicks / after.Impressions;
        Assert.True(ctr < ctrBefore * 0.55m);
        Assert.True(ctr < ctrAfter * 0.55m);
    }

    [Fact]
    public void Seeded_anomaly_conversions_zero_day_57_org_b_amazon()
    {
        var zero = Day(Channel.Amazon, "seed-org-b-amazon", 0, 57);
        Assert.Equal(0m, zero.Conversions);
        Assert.Equal(0m, zero.ConversionValue);
        Assert.True(zero.Spend > 0);
        Assert.True(Day(Channel.Amazon, "seed-org-b-amazon", 0, 56).Conversions > 0);
        Assert.True(Day(Channel.Amazon, "seed-org-b-amazon", 0, 58).Conversions > 0);
    }

    [Fact]
    public void Controls_weekend_dip_and_noise_day_present()
    {
        // Weekend dip: average weekend spend below weekday average.
        var days = DeterministicGenerator.Generate(
            Channel.Google, "seed-org-a-google", WindowEnd, Ct)
            .Where(d => d.CampaignIndex == 1).ToList();
        var weekend = days
            .Where(d => d.Date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            .Average(d => d.Spend);
        var weekday = days
            .Where(d => d.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Average(d => d.Spend);
        Assert.True(weekend < weekday);

        // Noise-day control exists but is small vs neighbours (Org C).
        var noise = Day(Channel.Google, "seed-org-c-google", 0, 50);
        var before = Day(Channel.Google, "seed-org-c-google", 0, 49);
        Assert.True(noise.Spend < before.Spend * 1.6m);
    }

    [Fact]
    public void Non_seed_account_has_no_anomalies()
    {
        // Conversions never zero on a clean account's first campaign,
        // and no day triples its neighbours.
        var days = DeterministicGenerator.Generate(
            Channel.Amazon, "mock-amazon-cleanaccount", WindowEnd, Ct)
            .Where(d => d.CampaignIndex == 0)
            .OrderBy(d => d.Date).ToList();
        Assert.All(days, d => Assert.True(d.Conversions > 0));
        for (var i = 1; i < days.Count - 1; i++)
        {
            Assert.True(days[i].Spend < days[i - 1].Spend * 2m);
        }
    }
}
