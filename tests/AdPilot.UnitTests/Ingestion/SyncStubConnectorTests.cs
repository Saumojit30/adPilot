using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Domain;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// T6 executor against a hand-built stub connector: restated values
/// overwrite in place, data-quality violations fail visibly with no
/// partial writes, duplicate raw campaign-days last-wins (design
/// §4/§6). SQLite substitute; RLS proof is CI.
/// </summary>
public sealed class SyncStubConnectorTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private readonly SyncTestHarness _harness;

    public SyncStubConnectorTests(SqliteSubstituteApiFactory factory)
    {
        factory.EnsureDatabaseCreated();
        _harness = new SyncTestHarness(factory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class StubConnector(
        Func<IReadOnlyList<RawDailyMetric>> rows) : IChannelConnector
    {
        public Channel Channel => Channel.Google;

        public Task<IReadOnlyList<ChannelAccount>> ListAccountsAsync(
            ChannelCredential credential, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ChannelAccount>>(
                [new("seed-org-a-google", "Stub", "INR", "UTC")]);

        public Task<ChannelPage<ChannelCampaign>> ListCampaignsAsync(
            ChannelCredential credential, string externalAccountId,
            PageRequest page, CancellationToken ct) =>
            Task.FromResult(new ChannelPage<ChannelCampaign>(
                [new("stub-campaign-1", "Stub Campaign",
                    CampaignStatus.Active, 100m)], null));

        public Task<ChannelPage<RawDailyMetric>> FetchDailyMetricsAsync(
            ChannelCredential credential, string externalAccountId,
            DateOnly from, DateOnly to, PageRequest page,
            CancellationToken ct) =>
            Task.FromResult(new ChannelPage<RawDailyMetric>(rows(), null));
    }

    private sealed class StubFactory(IChannelConnector connector)
        : IChannelConnectorFactory
    {
        public IChannelConnector For(Channel channel) => connector;
    }

    private static RawDailyMetric GoogleRow(
        DateOnly date, long costMicros, long impressions = 1000,
        long clicks = 50) =>
        new(Channel.Google, "stub-campaign-1", date,
            $$"""{"cost_micros":{{costMicros}},"impressions":{{impressions}},"clicks":{{clicks}},"conversions":2,"conversions_value":50,"currency":"INR"}""");

    [Fact]
    public async Task Restated_day_overwrites_in_place()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var date = new DateOnly(2026, 12, 1);
        var spendMicros = 1_500_000L;
        var factory = new StubFactory(
            new StubConnector(() => [GoogleRow(date, spendMicros)]));

        var first = await _harness.QueueAsync(orgId, account.Id, date, date);
        Assert.Equal(SyncExecutionOutcome.Succeeded,
            (await _harness.ExecuteAsync(orgId, first.Run.Id, factory)).Outcome);

        spendMicros = 2_500_000L;
        var second = await _harness.QueueAsync(orgId, account.Id, date, date);
        Assert.Equal(SyncExecutionOutcome.Succeeded,
            (await _harness.ExecuteAsync(orgId, second.Run.Id, factory)).Outcome);

        var rows = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking().ToListAsync(Ct));
        Assert.Single(rows);
        Assert.Equal(2.5000m, rows[0].Spend);
    }

    [Fact]
    public async Task Data_quality_violation_fails_run_no_partial_writes()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var date = new DateOnly(2026, 12, 1);
        var factory = new StubFactory(new StubConnector(() =>
            [GoogleRow(date, 1_000_000),
             GoogleRow(date.AddDays(1), 1_000_000, impressions: 10, clicks: 11)]));

        var queued = await _harness.QueueAsync(
            orgId, account.Id, date, date.AddDays(1));
        var result = await _harness.ExecuteAsync(orgId, queued.Run.Id, factory);

        Assert.Equal(SyncExecutionOutcome.Failed, result.Outcome);
        Assert.Contains("clicks > impressions", result.Error);
        Assert.Equal(0, await _harness.InOrgAsync(orgId,
            async db => await db.DailyCampaignMetrics.CountAsync(Ct)));
        // Raw pages persist for replay even though metrics did not land.
        Assert.Equal(1, await _harness.InOrgAsync(orgId,
            async db => await db.RawIngestions.CountAsync(Ct)));
    }

    [Fact]
    public async Task Duplicate_raw_campaign_day_last_wins()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var date = new DateOnly(2026, 12, 1);
        var factory = new StubFactory(new StubConnector(() =>
            [GoogleRow(date, 1_000_000), GoogleRow(date, 3_000_000)]));

        var queued = await _harness.QueueAsync(orgId, account.Id, date, date);
        var result = await _harness.ExecuteAsync(orgId, queued.Run.Id, factory);

        Assert.Equal(SyncExecutionOutcome.Succeeded, result.Outcome);
        Assert.Equal(1, result.RowsUpserted);
        var row = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking().SingleAsync(Ct));
        Assert.Equal(3.0000m, row.Spend);
    }
}
