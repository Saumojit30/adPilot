using AdPilot.Application.Ingestion;
using AdPilot.Application.Seed;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// T6 scheduler tick (decision 6) on the SQLite substitute: seeded
/// orgs sync end-to-end per-org, second tick queues nothing (not
/// due), Error accounts skipped, stale Running reclaimed, raw purge.
/// Real SQL Server worker loop is CI Testcontainers.
/// </summary>
public sealed class SyncSchedulerTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private readonly SqliteSubstituteApiFactory _factory;

    public SyncSchedulerTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SyncScheduler Scheduler() =>
        _factory.Services.GetRequiredService<SyncScheduler>();

    [Fact]
    public async Task Tick_syncs_seeded_orgs_then_nothing_due()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISeedService>()
                .RunAsync(Ct);
        }

        var first = await Scheduler().RunTickAsync(Ct);
        Assert.True(first.Organizations >= 3);
        Assert.True(first.Succeeded >= 6, $"succeeded={first.Succeeded}");
        Assert.Equal(0, first.Failed);

        // Every seeded account has 360 metrics in its own org.
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            var orgs = await db.Organizations.AsNoTracking()
                .Where(o => o.Name == "Org A" || o.Name == "Org B" || o.Name == "Org C")
                .ToListAsync(Ct);
            Assert.Equal(3, orgs.Count);
            foreach (var org in orgs)
            {
                using var orgScope = tenantScope.BeginOrganization(org.Id);
                Assert.Equal(720, await db.DailyCampaignMetrics.CountAsync(Ct));
                Assert.All(
                    await db.AdAccounts.AsNoTracking().ToListAsync(Ct),
                    a => Assert.NotNull(a.LastSyncUtc));
            }
        }

        var second = await Scheduler().RunTickAsync(Ct);
        Assert.Equal(0, second.Queued);
        Assert.Equal(0, second.Succeeded);
    }

    [Fact]
    public async Task Error_accounts_are_skipped_by_scheduler()
    {
        var harness = new SyncTestHarness(_factory);
        var (orgId, account) = await harness.CreateAccountAsync();
        await harness.InOrgAsync(orgId, async db =>
        {
            var stored = await db.AdAccounts.SingleAsync(
                a => a.Id == account.Id, Ct);
            stored.Status = AdAccountStatus.Error;
            await db.SaveChangesAsync(Ct);
            return true;
        });

        await Scheduler().RunTickAsync(Ct);

        Assert.Equal(0, await harness.InOrgAsync(orgId,
            async db => await db.SyncRuns.CountAsync(Ct)));
    }

    [Fact]
    public async Task Stale_running_run_is_reclaimed_and_raw_purged()
    {
        var harness = new SyncTestHarness(_factory);
        var (orgId, account) = await harness.CreateAccountAsync();
        var queued = await harness.QueueAsync(orgId, account.Id);
        await harness.InOrgAsync(orgId, async db =>
        {
            var run = await db.SyncRuns.SingleAsync(
                r => r.Id == queued.Run.Id, Ct);
            run.Status = SyncRunStatus.Running;
            run.StartedUtc = DateTime.UtcNow.AddHours(-2);
            db.RawIngestions.Add(new RawIngestion
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                SyncRunId = run.Id,
                PayloadJson = "[]",
                ReceivedUtc = DateTime.UtcNow.AddDays(-31),
            });
            await db.SaveChangesAsync(Ct);
            return true;
        });

        var report = await Scheduler().RunTickAsync(Ct);

        Assert.True(report.Reclaimed >= 1);
        Assert.True(report.RawPurged >= 1);
        var run = await harness.InOrgAsync(orgId, async db =>
            await db.SyncRuns.AsNoTracking()
                .SingleAsync(r => r.Id == queued.Run.Id, Ct));
        Assert.Equal(SyncRunStatus.Failed, run.Status);
        Assert.Equal("worker interrupted", run.Error);
        // The 31-day-old page is gone (the reclaim tick also queues and
        // executes a fresh sync for the account, writing new pages).
        Assert.Equal(0, await harness.InOrgAsync(orgId,
            async db => await db.RawIngestions
                .CountAsync(r => r.PayloadJson == "[]", Ct)));
    }
}
