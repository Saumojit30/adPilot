using System.Text.Json;
using AdPilot.Application.Connectors;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using Xunit;

namespace AdPilot.UnitTests.Connectors;

/// <summary>
/// Abstract connector contract suite (design §7) run against every
/// mock: determinism, inclusive ranges, pagination, cancellation,
/// typed errors, platform shapes. A real Phase-3 connector must pass
/// the same suite.
/// </summary>
public sealed class ConnectorContractTests
{
    private static readonly DateOnly WindowEnd = new(2026, 12, 19);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<Channel, string, string> SeedAccounts => new()
    {
        { Channel.Google, "seed-credential-org-a-google", "seed-org-a-google" },
        { Channel.Meta, "seed-credential-org-a-meta", "seed-org-a-meta" },
        { Channel.Amazon, "seed-credential-org-b-amazon", "seed-org-b-amazon" },
    };

    private static IChannelConnector Connector(Channel channel, MockFaultPlan? faults = null) =>
        channel switch
        {
            Channel.Google => new MockGoogleConnector(faults),
            Channel.Meta => new MockMetaConnector(faults),
            _ => new MockAmazonConnector(faults),
        };

    [Theory]
    [MemberData(nameof(SeedAccounts))]
    public async Task Discovery_returns_the_seed_account(
        Channel channel, string credential, string externalId)
    {
        var accounts = await Connector(channel).ListAccountsAsync(
            new ChannelCredential(credential), Ct);
        var account = Assert.Single(accounts);
        Assert.Equal(externalId, account.ExternalAccountId);
        Assert.False(string.IsNullOrWhiteSpace(account.Currency));
        Assert.False(string.IsNullOrWhiteSpace(account.TimeZone));
    }

    [Theory]
    [MemberData(nameof(SeedAccounts))]
    public async Task Campaigns_and_metrics_are_deterministic(
        Channel channel, string credential, string externalId)
    {
        var connector = Connector(channel);
        var from = WindowEnd.AddDays(-59);
        var first = await connector.FetchDailyMetricsAsync(
            new ChannelCredential(credential), externalId, from, WindowEnd,
            new PageRequest(PageSize: 1000), Ct);
        var second = await Connector(channel).FetchDailyMetricsAsync(
            new ChannelCredential(credential), externalId, from, WindowEnd,
            new PageRequest(PageSize: 1000), Ct);
        Assert.Equal(
            JsonSerializer.Serialize(first.Items),
            JsonSerializer.Serialize(second.Items));
        Assert.Equal(6 * 60, first.Items.Count);
        Assert.Null(first.NextPageToken);
        // Inclusive both ends.
        Assert.Equal(from, first.Items.Min(m => m.Date));
        Assert.Equal(WindowEnd, first.Items.Max(m => m.Date));
    }

    [Theory]
    [MemberData(nameof(SeedAccounts))]
    public async Task Pagination_slices_and_terminates(
        Channel channel, string credential, string externalId)
    {
        var connector = Connector(channel);
        var seen = new List<ChannelCampaign>();
        string? token = null;
        do
        {
            var page = await connector.ListCampaignsAsync(
                new ChannelCredential(credential), externalId,
                new PageRequest(token, PageSize: 2), Ct);
            seen.AddRange(page.Items);
            token = page.NextPageToken;
        }
        while (token is not null);

        Assert.Equal(6, seen.Count);
        Assert.Equal(6, seen.Select(c => c.ExternalCampaignId).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(SeedAccounts))]
    public async Task Empty_credential_and_unknown_account_are_auth_errors(
        Channel channel, string credential, string externalId)
    {
        var connector = Connector(channel);
        await Assert.ThrowsAsync<ConnectorAuthException>(() =>
            connector.ListAccountsAsync(new ChannelCredential(""), Ct));
        await Assert.ThrowsAsync<ConnectorAuthException>(() =>
            connector.ListCampaignsAsync(
                new ChannelCredential(credential), "not-my-account",
                new PageRequest(), Ct));
        await Assert.ThrowsAsync<ConnectorAuthException>(() =>
            connector.FetchDailyMetricsAsync(
                new ChannelCredential(credential), "not-my-account",
                WindowEnd.AddDays(-7), WindowEnd, new PageRequest(), Ct));
        _ = externalId;
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Connector(Channel.Google).FetchDailyMetricsAsync(
                new ChannelCredential("seed-credential-org-a-google"),
                "seed-org-a-google", WindowEnd.AddDays(-59), WindowEnd,
                new PageRequest(), cts.Token));
    }

    [Fact]
    public async Task Invalid_ranges_rejected()
    {
        var connector = Connector(Channel.Google);
        var credential = new ChannelCredential("seed-credential-org-a-google");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            connector.FetchDailyMetricsAsync(
                credential, "seed-org-a-google", WindowEnd,
                WindowEnd.AddDays(-1), new PageRequest(), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            connector.FetchDailyMetricsAsync(
                credential, "seed-org-a-google", WindowEnd.AddDays(-400),
                WindowEnd, new PageRequest(), Ct));
    }

    [Fact]
    public async Task Platform_shapes_preserve_native_units()
    {
        var from = WindowEnd.AddDays(-59);

        var google = await Connector(Channel.Google).FetchDailyMetricsAsync(
            new ChannelCredential("seed-credential-org-a-google"),
            "seed-org-a-google", from, WindowEnd,
            new PageRequest(PageSize: 1000), Ct);
        var googlePayload = JsonSerializer.Deserialize<GoogleDailyMetricPayload>(
            google.Items.First(m => m.Date == WindowEnd).PayloadJson)!;
        // Micros: six orders of magnitude above major-unit spend.
        Assert.True(googlePayload.CostMicros > 10_000_000);
        Assert.Contains("cost_micros", google.Items[0].PayloadJson);

        var meta = await Connector(Channel.Meta).FetchDailyMetricsAsync(
            new ChannelCredential("seed-credential-org-a-meta"),
            "seed-org-a-meta", from, WindowEnd,
            new PageRequest(PageSize: 1000), Ct);
        var metaPayload = JsonSerializer.Deserialize<MetaDailyMetricPayload>(
            meta.Items.First(m => m.Date == WindowEnd).PayloadJson)!;
        Assert.Contains(".", metaPayload.Spend);
        Assert.Single(metaPayload.Actions);
        Assert.Contains("actions", meta.Items[0].PayloadJson);

        var amazon = await Connector(Channel.Amazon).FetchDailyMetricsAsync(
            new ChannelCredential("seed-credential-org-b-amazon"),
            "seed-org-b-amazon", from, WindowEnd,
            new PageRequest(PageSize: 1000), Ct);
        var amazonPayload = JsonSerializer.Deserialize<AmazonDailyMetricPayload>(
            amazon.Items.First(m => m.Date == WindowEnd).PayloadJson)!;
        Assert.True(amazonPayload.CostCents > 1_000);
        Assert.Contains("attributed_sales", amazon.Items[0].PayloadJson);
    }

    [Fact]
    public async Task Arbitrary_credential_discovers_stable_synthetic_account()
    {
        var first = await Connector(Channel.Google).ListAccountsAsync(
            new ChannelCredential("some-typed-secret"), Ct);
        var second = await Connector(Channel.Google).ListAccountsAsync(
            new ChannelCredential("some-typed-secret"), Ct);
        Assert.Equal(first[0].ExternalAccountId, second[0].ExternalAccountId);
        Assert.StartsWith("mock-google-", first[0].ExternalAccountId);
    }

    [Fact]
    public async Task Fault_seam_transient_counts_down_then_recovers()
    {
        var connector = Connector(Channel.Google,
            new MockFaultPlan(MockFaultKind.Transient, failNextCalls: 2));
        var credential = new ChannelCredential("seed-credential-org-a-google");
        await Assert.ThrowsAsync<ConnectorTransientException>(() =>
            connector.ListAccountsAsync(credential, Ct));
        await Assert.ThrowsAsync<ConnectorTransientException>(() =>
            connector.ListAccountsAsync(credential, Ct));
        var accounts = await connector.ListAccountsAsync(credential, Ct);
        Assert.Single(accounts);
    }

    [Fact]
    public async Task Fault_seam_rate_limit_carries_retry_after_and_auth_is_permanent()
    {
        var credential = new ChannelCredential("seed-credential-org-a-google");
        var limited = Connector(Channel.Google, new MockFaultPlan(
            MockFaultKind.RateLimited, failNextCalls: 1,
            retryAfter: TimeSpan.FromSeconds(45)));
        var ex = await Assert.ThrowsAsync<ConnectorRateLimitedException>(() =>
            limited.ListAccountsAsync(credential, Ct));
        Assert.Equal(TimeSpan.FromSeconds(45), ex.RetryAfter);

        var auth = Connector(Channel.Google,
            new MockFaultPlan(MockFaultKind.Auth));
        await Assert.ThrowsAsync<ConnectorAuthException>(() =>
            auth.ListAccountsAsync(credential, Ct));
        await Assert.ThrowsAsync<ConnectorAuthException>(() =>
            auth.ListAccountsAsync(credential, Ct));
    }

    [Fact]
    public void Credential_tostring_is_redacted()
    {
        var credential = new ChannelCredential("super-secret-value");
        Assert.DoesNotContain("super-secret-value", credential.ToString());
    }
}
