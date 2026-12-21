using AdPilot.Application.Anomalies;
using AdPilot.Application.Ingestion;
using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.Anomalies;
using AdPilot.Infrastructure.Ingestion;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// First-sync latency fix (CI 50715364178): the due-check tick is
/// 1 minute by default (Sync:TickMinutes), so a never-synced
/// account created after a tick is picked up on the next tick
/// instead of waiting out an hourly sleep; the due rule itself is
/// unchanged. The T10 anomaly sweep stays hourly
/// (Anomaly:SweepMinutes), decoupled from the tick cadence.
/// SQLite substitute proves application logic only.
/// </summary>
public sealed class SyncTickCadenceTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private readonly SqliteSubstituteApiFactory _factory;

    public SyncTickCadenceTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IConfiguration Config(
        params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.ToDictionary(
                e => e.Key, e => (string?)e.Value))
            .Build();

    [Fact]
    public void Tick_defaults_to_one_minute_and_config_overrides()
    {
        var defaults = new ServiceCollection()
            .AddAdPilotIngestion(Config())
            .BuildServiceProvider()
            .GetRequiredService<SyncOptions>();
        Assert.Equal(TimeSpan.FromMinutes(1), defaults.TickInterval);
        // Due rule unchanged: daily freshness, Error skipped (IsDue).
        Assert.Equal(TimeSpan.FromHours(24), defaults.DueAfter);

        var overridden = new ServiceCollection()
            .AddAdPilotIngestion(Config(("Sync:TickMinutes", "7")))
            .BuildServiceProvider()
            .GetRequiredService<SyncOptions>();
        Assert.Equal(TimeSpan.FromMinutes(7), overridden.TickInterval);

        // Non-positive config falls back to the default, never a
        // busy loop.
        var invalid = new ServiceCollection()
            .AddAdPilotIngestion(Config(("Sync:TickMinutes", "0")))
            .BuildServiceProvider()
            .GetRequiredService<SyncOptions>();
        Assert.Equal(TimeSpan.FromMinutes(1), invalid.TickInterval);
    }

    [Fact]
    public void Anomaly_sweep_interval_defaults_hourly_and_config_overrides()
    {
        var defaults = new ServiceCollection()
            .AddAdPilotAnomalies(Config())
            .BuildServiceProvider()
            .GetRequiredService<AnomalyOptions>();
        Assert.Equal(TimeSpan.FromHours(1), defaults.SweepInterval);

        var overridden = new ServiceCollection()
            .AddAdPilotAnomalies(Config(("Anomaly:SweepMinutes", "15")))
            .BuildServiceProvider()
            .GetRequiredService<AnomalyOptions>();
        Assert.Equal(TimeSpan.FromMinutes(15), overridden.SweepInterval);
    }

    [Fact]
    public async Task Never_synced_account_is_picked_up_on_next_tick()
    {
        var scheduler = _factory.Services
            .GetRequiredService<SyncScheduler>();

        // A tick with nothing new due for this account (it does not
        // exist yet) — the CI race: Worker ticked before seed.
        await scheduler.RunTickAsync(Ct);

        var harness = new SyncTestHarness(_factory);
        var (orgId, account) = await harness.CreateAccountAsync();
        Assert.Null(account.LastSyncUtc);

        var next = await scheduler.RunTickAsync(Ct);
        Assert.True(next.Queued >= 1, $"queued={next.Queued}");
        Assert.True(next.Succeeded >= 1, $"succeeded={next.Succeeded}");

        var synced = await harness.InOrgAsync(orgId, async db =>
            await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == account.Id, Ct));
        Assert.NotNull(synced.LastSyncUtc);
        Assert.True(await harness.InOrgAsync(orgId,
            async db => await db.DailyCampaignMetrics.CountAsync(Ct)) > 0);
    }

    [Fact]
    public async Task Anomaly_sweep_runs_first_tick_then_waits_interval()
    {
        // Fresh scheduler (own cadence state) over the factory's
        // services, fake clock so the hour is crossed exactly.
        var start = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(start);
        var scheduler = new SyncScheduler(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            _factory.Services.GetRequiredService<ITenantScope>(),
            new SyncOptions(),
            clock,
            new AnomalyOptions());

        var first = await scheduler.RunTickAsync(Ct);
        Assert.True(first.AnomalySweepRan);

        // One minute later (next due-check tick): no sweep.
        clock.Set(start.AddMinutes(1));
        var second = await scheduler.RunTickAsync(Ct);
        Assert.False(second.AnomalySweepRan);

        // Just before the hour: still no sweep.
        clock.Set(start.AddMinutes(59));
        var third = await scheduler.RunTickAsync(Ct);
        Assert.False(third.AnomalySweepRan);

        // At the hour: sweep runs again.
        clock.Set(start.AddHours(1));
        var fourth = await scheduler.RunTickAsync(Ct);
        Assert.True(fourth.AnomalySweepRan);
    }
}
