using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// T6 executor on the SQLite substitute (FR-3.1–FR-3.5, US-3,
/// design §8): idempotent backfill, seeded anomalies surviving
/// normalization, fault-seam retry with fake clock, auth/decrypt/FX/
/// data-quality failure shapes, replay, queue/claim/reclaim.
/// RLS/upsert-under-RLS proof is CI Testcontainers.
/// </summary>
public sealed class SyncExecutorTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private static readonly DateOnly WindowEnd = new(2026, 12, 19);
    private readonly SyncTestHarness _harness;
    private readonly SqliteSubstituteApiFactory _factory;

    public SyncExecutorTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _harness = new SyncTestHarness(factory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<SyncExecutionResult> QueueAndExecuteAsync(
        Guid orgId, Guid accountId,
        IChannelConnectorFactory? connectors = null,
        TimeProvider? clock = null)
    {
        var queued = await _harness.QueueAsync(
            orgId, accountId, WindowEnd.AddDays(-59), WindowEnd);
        return await _harness.ExecuteAsync(
            orgId, queued.Run.Id, connectors, clock);
    }

    [Fact]
    public async Task Backfill_twice_no_duplicates_no_drift_us3()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();

        var first = await QueueAndExecuteAsync(orgId, account.Id);
        Assert.Equal(SyncExecutionOutcome.Succeeded, first.Outcome);
        Assert.Equal(360, first.RowsUpserted);

        var snapshot = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking()
                .OrderBy(m => m.CampaignId).ThenBy(m => m.MetricDate)
                .Select(m => new
                {
                    m.CampaignId, m.MetricDate, m.Spend, m.Impressions,
                    m.Clicks, m.Conversions, m.ConversionValue, m.FxRate,
                }).ToListAsync(Ct));
        Assert.Equal(360, snapshot.Count);

        var second = await QueueAndExecuteAsync(orgId, account.Id);
        Assert.Equal(SyncExecutionOutcome.Succeeded, second.Outcome);

        var after = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking()
                .OrderBy(m => m.CampaignId).ThenBy(m => m.MetricDate)
                .Select(m => new
                {
                    m.CampaignId, m.MetricDate, m.Spend, m.Impressions,
                    m.Clicks, m.Conversions, m.ConversionValue, m.FxRate,
                }).ToListAsync(Ct));
        Assert.Equal(snapshot.Count, after.Count);
        Assert.Equal(
            snapshot.Select(m => (m.CampaignId, m.MetricDate, m.Spend,
                m.Impressions, m.Clicks, m.Conversions, m.ConversionValue)),
            after.Select(m => (m.CampaignId, m.MetricDate, m.Spend,
                m.Impressions, m.Clicks, m.Conversions, m.ConversionValue)));

        // Health + audit + raw pages landed (FR-2.4 closes T5 deviation).
        var stored = await _harness.InOrgAsync(orgId, async db => new
        {
            Account = await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == account.Id, Ct),
            Campaigns = await db.Campaigns.CountAsync(Ct),
            RawPages = await db.RawIngestions.CountAsync(Ct),
            Actions = await db.AuditLogs.AsNoTracking()
                .Select(a => a.Action).ToListAsync(Ct),
        });
        Assert.NotNull(stored.Account.LastSyncUtc);
        Assert.Null(stored.Account.LastError);
        Assert.Equal(6, stored.Campaigns);
        Assert.True(stored.RawPages >= 4); // 360 rows, page size 100, x2 runs
        Assert.Contains(AuditActions.AdAccountSyncRequested, stored.Actions);
        Assert.Contains(AuditActions.AdAccountSyncSucceeded, stored.Actions);
    }

    [Fact]
    public async Task Seeded_anomalies_survive_normalization_exact_values()
    {
        // Org A Google spend x3 on day 52, Org A Meta CTR -60% day 55,
        // Org B Amazon conversions -> 0 day 57 (design §2, T10 depends).
        var (orgA, google) = await _harness.CreateAccountAsync();
        var (_, meta) = await _harness.CreateAccountAsync(
            channel: Channel.Meta,
            externalAccountId: "seed-org-a-meta",
            credential: "seed-credential-org-a-meta");
        // Meta account created in its own org by the harness; sync each
        // in its own tenant and compare against generator expectations.
        var metaOrg = meta.OrganizationId;
        var (orgB, amazon) = await _harness.CreateAccountAsync(
            reportingCurrency: "USD", channel: Channel.Amazon,
            externalAccountId: "seed-org-b-amazon",
            credential: "seed-credential-org-b-amazon",
            accountCurrency: "USD");

        Assert.Equal(SyncExecutionOutcome.Succeeded,
            (await QueueAndExecuteAsync(orgA, google.Id)).Outcome);
        Assert.Equal(SyncExecutionOutcome.Succeeded,
            (await QueueAndExecuteAsync(metaOrg, meta.Id)).Outcome);
        Assert.Equal(SyncExecutionOutcome.Succeeded,
            (await QueueAndExecuteAsync(orgB, amazon.Id)).Outcome);

        await AssertAnomalyAsync(
            orgA, Channel.Google, "seed-org-a-google", dayOffset: 52);
        await AssertAnomalyAsync(
            metaOrg, Channel.Meta, "seed-org-a-meta", dayOffset: 55);
        await AssertAnomalyAsync(
            orgB, Channel.Amazon, "seed-org-b-amazon", dayOffset: 57);
    }

    private async Task AssertAnomalyAsync(
        Guid orgId, Channel channel, string externalAccountId, int dayOffset)
    {
        var expected = DeterministicGenerator
            .Generate(channel, externalAccountId, WindowEnd)
            .Single(d => d.CampaignIndex == 0
                         && d.Date == WindowEnd.AddDays(-(60 - dayOffset)));
        var row = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking()
                .Join(db.Campaigns.AsNoTracking(),
                    m => m.CampaignId, c => c.Id, (m, c) => new { m, c })
                .Where(x => x.c.ExternalCampaignId
                            == $"{externalAccountId}-campaign-1"
                            && x.m.MetricDate == expected.Date)
                .Select(x => x.m)
                .SingleAsync(Ct));
        Assert.Equal(expected.Spend, row.Spend);
        Assert.Equal(expected.Impressions, row.Impressions);
        Assert.Equal(expected.Clicks, row.Clicks);
        if (channel == Channel.Amazon)
        {
            // Integer purchases: anomaly conversions are exactly zero.
            Assert.Equal(0m, row.Conversions);
            Assert.Equal(0m, row.ConversionValue);
        }
        else
        {
            Assert.Equal(expected.Conversions, row.Conversions);
            Assert.Equal(expected.ConversionValue, row.ConversionValue);
        }
    }

    [Fact]
    public async Task Transient_twice_then_success_with_exact_backoff()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var faults = new MockFaultPlan(MockFaultKind.Transient, failNextCalls: 2);

        var result = await QueueAndExecuteAsync(
            orgId, account.Id,
            SyncTestHarness.FaultyFactory(Channel.Google, faults), clock);

        Assert.Equal(SyncExecutionOutcome.Succeeded, result.Outcome);
        Assert.Equal(
            [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8)], clock.Delays);
        Assert.Equal(360, await _harness.InOrgAsync(orgId,
            async db => await db.DailyCampaignMetrics.CountAsync(Ct)));
    }

    [Fact]
    public async Task Rate_limit_honours_retry_after_capped_at_two_minutes()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var faults = new MockFaultPlan(
            MockFaultKind.RateLimited, failNextCalls: 1,
            retryAfter: TimeSpan.FromMinutes(10));

        var result = await QueueAndExecuteAsync(
            orgId, account.Id,
            SyncTestHarness.FaultyFactory(Channel.Google, faults), clock);

        Assert.Equal(SyncExecutionOutcome.Succeeded, result.Outcome);
        Assert.Equal([TimeSpan.FromMinutes(2)], clock.Delays);
    }

    [Fact]
    public async Task Retry_budget_exhaustion_fails_run_health_shows_error()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var faults = new MockFaultPlan(MockFaultKind.Transient, failNextCalls: 99);

        var result = await QueueAndExecuteAsync(
            orgId, account.Id,
            SyncTestHarness.FaultyFactory(Channel.Google, faults), clock);

        Assert.Equal(SyncExecutionOutcome.Failed, result.Outcome);
        Assert.Equal(3, clock.Delays.Count);
        var stored = await _harness.InOrgAsync(orgId, async db => new
        {
            Account = await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == account.Id, Ct),
            Metrics = await db.DailyCampaignMetrics.CountAsync(Ct),
            Run = await db.SyncRuns.AsNoTracking()
                .SingleAsync(r => r.Id == result.SyncRunId, Ct),
        });
        Assert.Equal(0, stored.Metrics); // no partial-window writes
        Assert.Null(stored.Account.LastSyncUtc);
        Assert.NotNull(stored.Account.LastError);
        Assert.Equal(AdAccountStatus.Connected, stored.Account.Status);
        Assert.Equal(SyncRunStatus.Failed, stored.Run.Status);
    }

    [Fact]
    public async Task Auth_failure_marks_error_without_retry()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var faults = new MockFaultPlan(MockFaultKind.Auth);

        var result = await QueueAndExecuteAsync(
            orgId, account.Id,
            SyncTestHarness.FaultyFactory(Channel.Google, faults), clock);

        Assert.Equal(SyncExecutionOutcome.Failed, result.Outcome);
        Assert.Empty(clock.Delays);
        var stored = await _harness.InOrgAsync(orgId, async db =>
            await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == account.Id, Ct));
        Assert.Equal(AdAccountStatus.Error, stored.Status);
        Assert.Contains("rejected the credential", stored.LastError);
    }

    [Fact]
    public async Task Decrypt_failure_marks_error_generic_text()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        await _harness.InOrgAsync(orgId, async db =>
        {
            var stored = await db.AdAccounts.SingleAsync(
                a => a.Id == account.Id, Ct);
            stored.EncryptedCredential = "v1:not-valid-ciphertext";
            await db.SaveChangesAsync(Ct);
            return true;
        });

        var result = await QueueAndExecuteAsync(orgId, account.Id);

        Assert.Equal(SyncExecutionOutcome.Failed, result.Outcome);
        var stored = await _harness.InOrgAsync(orgId, async db =>
            await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == account.Id, Ct));
        Assert.Equal(AdAccountStatus.Error, stored.Status);
        Assert.Equal(
            "Stored credential could not be decrypted.", stored.LastError);
    }

    [Fact]
    public async Task Fx_missing_pair_fails_before_writes_decision1()
    {
        var (orgId, account) = await _harness.CreateAccountAsync(
            reportingCurrency: "EUR");

        var result = await QueueAndExecuteAsync(orgId, account.Id);

        Assert.Equal(SyncExecutionOutcome.Failed, result.Outcome);
        Assert.Contains("fx rate missing: INR->EUR", result.Error);
        Assert.Equal(0, await _harness.InOrgAsync(orgId,
            async db => await db.DailyCampaignMetrics.CountAsync(Ct)));
    }

    [Fact]
    public async Task Cross_currency_rows_carry_stamped_rate()
    {
        var (orgId, account) = await _harness.CreateAccountAsync(
            reportingCurrency: "USD");

        var result = await QueueAndExecuteAsync(orgId, account.Id);

        Assert.Equal(SyncExecutionOutcome.Succeeded, result.Outcome);
        var rates = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking()
                .Select(m => m.FxRate).Distinct().ToListAsync(Ct));
        Assert.Equal([0.01201201m], rates);
    }

    [Fact]
    public async Task Duplicate_queue_returns_existing_run_and_claim_race_loses()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var first = await _harness.QueueAsync(orgId, account.Id);
        var second = await _harness.QueueAsync(orgId, account.Id);
        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Run.Id, second.Run.Id);

        var executed = await _harness.ExecuteAsync(orgId, first.Run.Id);
        Assert.Equal(SyncExecutionOutcome.Succeeded, executed.Outcome);
        // Re-executing a finished run is a no-op skip.
        var again = await _harness.ExecuteAsync(orgId, first.Run.Id);
        Assert.Equal(SyncExecutionOutcome.Skipped, again.Outcome);
    }

    [Fact]
    public async Task Window_resolution_backfill_then_incremental_overlap()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var clock = new FakeTimeProvider(
            new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var first = await _harness.QueueAsync(
            orgId, account.Id, clock: clock);
        Assert.Equal(new DateOnly(2026, 10, 21), first.Run.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 19), first.Run.ToDate);
        Assert.Equal(SyncExecutionOutcome.Succeeded,
            (await _harness.ExecuteAsync(orgId, first.Run.Id, clock: clock))
            .Outcome);

        clock.Set(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var second = await _harness.QueueAsync(
            orgId, account.Id, clock: clock);
        // Last success ToDate 12-19 minus 3-day overlap -> 12-16..12-21.
        Assert.Equal(new DateOnly(2026, 12, 16), second.Run.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 21), second.Run.ToDate);
    }

    [Fact]
    public async Task Replay_restores_values_without_platform_call()
    {
        var (orgId, account) = await _harness.CreateAccountAsync();
        var synced = await QueueAndExecuteAsync(orgId, account.Id);
        Assert.Equal(SyncExecutionOutcome.Succeeded, synced.Outcome);

        // Corrupt one row, then replay from stored raw payloads.
        var original = await _harness.InOrgAsync(orgId, async db =>
        {
            var row = await db.DailyCampaignMetrics
                .OrderBy(m => m.MetricDate).FirstAsync(Ct);
            var spend = row.Spend;
            row.Spend = 999999m;
            await db.SaveChangesAsync(Ct);
            return spend;
        });

        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<AdPilot.Application.Tenancy.ITenantScope>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var executor = new SyncExecutor(
            scope.ServiceProvider
                .GetRequiredService<AdPilot.Application.Tenancy.ITenantContext>(),
            scope.ServiceProvider.GetRequiredService<ISyncStore>(),
            // Connector that would fail if called: replay must not call it.
            SyncTestHarness.FaultyFactory(
                Channel.Google, new MockFaultPlan(MockFaultKind.Auth)),
            scope.ServiceProvider.GetRequiredService<ICredentialProtector>(),
            scope.ServiceProvider.GetRequiredService<IFxRateProvider>(),
            new NoOpSyncCompletionHook(), new SyncOptions(),
            TimeProvider.System);
        var replayed = await executor.ReplayRunAsync(synced.SyncRunId, Ct);

        Assert.Equal(SyncExecutionOutcome.Succeeded, replayed.Outcome);
        var restored = await _harness.InOrgAsync(orgId, async db =>
            await db.DailyCampaignMetrics.AsNoTracking()
                .OrderBy(m => m.MetricDate)
                .Select(m => m.Spend).FirstAsync(Ct));
        Assert.Equal(original, restored);
        Assert.Equal(360, await _harness.InOrgAsync(orgId,
            async db => await db.DailyCampaignMetrics.CountAsync(Ct)));
    }
}
