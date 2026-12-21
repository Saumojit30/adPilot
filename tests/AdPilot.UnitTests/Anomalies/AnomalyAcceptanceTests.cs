using AdPilot.Application.Anomalies;
using AdPilot.Application.Ingestion;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Seed;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using AdPilot.UnitTests.Ingestion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Anomalies;

/// <summary>
/// T10 seeded acceptance (design §8, backlog done-when): seed Orgs
/// A/B/C, sync all accounts through the real scheduler (post-sync
/// hook evaluates), exactly 3 pinned alerts and no others — weekend,
/// noise and paused controls silent. SQLite substitute proves
/// application logic; RLS/concurrent dedupe are CI Testcontainers.
/// </summary>
public sealed class AnomalyAcceptanceTests
{
    // Fresh substitute DB per test: the restatement test mutates
    // seeded metrics and must not leak into the acceptance test.
    private SqliteSubstituteApiFactory _factory = null!;

    private SqliteSubstituteApiFactory NewFactory()
    {
        _factory = new SqliteSubstituteApiFactory();
        _factory.EnsureDatabaseCreated();
        return _factory;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Dictionary<string, Organization>> SeedAndSyncAsync()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISeedService>()
                .RunAsync(Ct);
        }

        var scheduler = _factory.Services.GetRequiredService<SyncScheduler>();
        var report = await scheduler.RunTickAsync(Ct);
        Assert.Equal(0, report.Failed);

        using var readScope = _factory.Services.CreateScope();
        var db = readScope.ServiceProvider
            .GetRequiredService<AdPilotDbContext>();
        var orgs = await db.Organizations.AsNoTracking()
            .Where(o => o.Name == "Org A" || o.Name == "Org B"
                        || o.Name == "Org C")
            .ToListAsync(Ct);
        Assert.Equal(3, orgs.Count);
        return orgs.ToDictionary(o => o.Name);
    }

    private async Task<List<(Anomaly Anomaly, string CampaignName, int DayNumber)>>
        AlertsAsync(Guid orgId)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var anomalies = await db.Anomalies.AsNoTracking()
            .OrderBy(a => a.MetricDate).ToListAsync(Ct);
        var campaigns = await db.Campaigns.AsNoTracking()
            .ToDictionaryAsync(c => c.Id, c => c.Name, Ct);
        var windowStart = await db.DailyCampaignMetrics.AsNoTracking()
            .MinAsync(m => m.MetricDate, Ct);
        return anomalies.Select(a => (
            a,
            campaigns[a.CampaignId],
            a.MetricDate.DayNumber - windowStart.DayNumber + 1)).ToList();
    }

    [Fact]
    public async Task Seeded_backfill_produces_exactly_three_pinned_alerts()
    {
        using var factory = NewFactory();
        var orgs = await SeedAndSyncAsync();

        var orgA = await AlertsAsync(orgs["Org A"].Id);
        var orgB = await AlertsAsync(orgs["Org B"].Id);
        var orgC = await AlertsAsync(orgs["Org C"].Id);

        Assert.Equal(2, orgA.Count);
        Assert.Single(orgB);
        Assert.Empty(orgC);

        var spend = orgA.Single(a => a.Anomaly.MetricName == MetricName.Spend);
        Assert.Equal("Brand Search", spend.CampaignName);
        Assert.Equal(52, spend.DayNumber);
        Assert.Equal(Severity.High, spend.Anomaly.Severity);
        Assert.Equal(AnomalyStatus.Open, spend.Anomaly.Status);
        Assert.Contains("times the 14-day median", spend.Anomaly.Explanation);

        var ctr = orgA.Single(a => a.Anomaly.MetricName == MetricName.Ctr);
        Assert.Equal("Prospecting", ctr.CampaignName);
        Assert.Equal(55, ctr.DayNumber);
        Assert.Equal(Severity.High, ctr.Anomaly.Severity);

        var conversions = orgB.Single();
        Assert.Equal(MetricName.Conversions, conversions.Anomaly.MetricName);
        Assert.Equal("Sponsored Products", conversions.CampaignName);
        Assert.Equal(57, conversions.DayNumber);
        Assert.Equal(Severity.High, conversions.Anomaly.Severity);
        Assert.Equal(0m, conversions.Anomaly.Observed);

        // Audit: one anomaly.detected per alert, system actor.
        foreach (var org in orgs.Values)
        {
            using var scope = _factory.Services.CreateScope();
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(org.Id);
            var detected = await db.AuditLogs.AsNoTracking()
                .Where(a => a.Action == AuditActions.AnomalyDetected)
                .ToListAsync(Ct);
            var expected = org.Name == "Org A" ? 2
                : org.Name == "Org B" ? 1 : 0;
            Assert.Equal(expected, detected.Count);
            Assert.All(detected, a => Assert.Null(a.UserId));
        }
    }

    [Fact]
    public async Task Resync_and_sweep_create_no_duplicates_and_keep_dismissal()
    {
        using var factory = NewFactory();
        var orgs = await SeedAndSyncAsync();
        var orgA = orgs["Org A"];

        // Dismiss the spend alert directly (API covered separately).
        Guid dismissedId;
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(orgA.Id);
            var spend = await db.Anomalies
                .SingleAsync(a => a.MetricName == MetricName.Spend, Ct);
            spend.Status = AnomalyStatus.Dismissed;
            dismissedId = spend.Id;
            await db.SaveChangesAsync(Ct);
        }

        // Re-evaluate every account window + sweep: zero new rows.
        foreach (var org in orgs.Values)
        {
            using var scope = _factory.Services.CreateScope();
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            var evaluator = scope.ServiceProvider
                .GetRequiredService<IAnomalyEvaluator>();
            using var orgScope = tenantScope.BeginOrganization(org.Id);
            var accounts = await db.AdAccounts.AsNoTracking().ToListAsync(Ct);
            var windowStart = await db.DailyCampaignMetrics.AsNoTracking()
                .MinAsync(m => m.MetricDate, Ct);
            var windowEnd = await db.DailyCampaignMetrics.AsNoTracking()
                .MaxAsync(m => m.MetricDate, Ct);
            foreach (var account in accounts)
            {
                var report = await evaluator.EvaluateAccountAsync(
                    org.Id, account.Id, windowStart, windowEnd, Ct);
                Assert.Equal(0, report.Created);
            }

            var sweep = await evaluator.SweepOrganizationAsync(7, Ct);
            Assert.Equal(0, sweep.Created);
        }

        var after = await AlertsAsync(orgA.Id);
        Assert.Equal(2, after.Count);
        var dismissed = after.Single(a => a.Anomaly.Id == dismissedId);
        Assert.Equal(AnomalyStatus.Dismissed, dismissed.Anomaly.Status);
    }

    [Fact]
    public async Task Restatement_clearing_condition_auto_resolves_open_alert()
    {
        using var factory = NewFactory();
        var orgs = await SeedAndSyncAsync();
        var orgA = orgs["Org A"];

        DateOnly anomalyDate;
        Guid accountId;
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(orgA.Id);
            var spend = await db.Anomalies.AsNoTracking()
                .SingleAsync(a => a.MetricName == MetricName.Spend, Ct);
            anomalyDate = spend.MetricDate;
            var metric = await db.DailyCampaignMetrics
                .SingleAsync(m => m.CampaignId == spend.CampaignId
                                  && m.MetricDate == anomalyDate, Ct);
            // Restate the spike away (back to a normal day).
            metric.Spend /= 3m;
            accountId = await db.Campaigns.AsNoTracking()
                .Where(c => c.Id == spend.CampaignId)
                .Select(c => c.AdAccountId).SingleAsync(Ct);
            await db.SaveChangesAsync(Ct);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var evaluator = scope.ServiceProvider
                .GetRequiredService<IAnomalyEvaluator>();
            using var orgScope = tenantScope.BeginOrganization(orgA.Id);
            var report = await evaluator.EvaluateAccountAsync(
                orgA.Id, accountId, anomalyDate, anomalyDate, Ct);
            Assert.Equal(1, report.AutoResolved);
        }

        var after = await AlertsAsync(orgA.Id);
        var resolved = after.Single(
            a => a.Anomaly.MetricName == MetricName.Spend);
        Assert.Equal(AnomalyStatus.Dismissed, resolved.Anomaly.Status);
        Assert.Null(resolved.Anomaly.ResolvedBy);
        Assert.NotNull(resolved.Anomaly.ResolvedUtc);

        using var auditScope = _factory.Services.CreateScope();
        var auditTenant = auditScope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var auditDb = auditScope.ServiceProvider
            .GetRequiredService<AdPilotDbContext>();
        using var auditOrg = auditTenant.BeginOrganization(orgA.Id);
        Assert.Equal(1, await auditDb.AuditLogs.CountAsync(
            a => a.Action == AuditActions.AnomalyAutoResolved, Ct));
    }

    private sealed class ThrowingHook : ISyncCompletionHook
    {
        public Task OnSyncSucceededAsync(
            Guid organizationId, Guid adAccountId, Guid syncRunId,
            CancellationToken ct) =>
            throw new InvalidOperationException("hook exploded");
    }

    [Fact]
    public async Task Hook_failure_never_fails_sync_and_sweep_heals()
    {
        using var factory = NewFactory();
        var harness = new SyncTestHarness(_factory);
        // Amazon day-57 conversions anomaly is inside the sweep's
        // trailing 7 days (days 54-60).
        var (orgId, account) = await harness.CreateAccountAsync(
            reportingCurrency: "USD", channel: Channel.Amazon,
            externalAccountId: "seed-org-b-amazon",
            credential: "seed-credential-org-b-amazon",
            accountCurrency: "USD");
        var queued = await harness.QueueAsync(orgId, account.Id);
        var result = await harness.ExecuteAsync(
            orgId, queued.Run.Id, hook: new ThrowingHook());
        Assert.Equal(SyncExecutionOutcome.Succeeded, result.Outcome);

        // No hook evaluation happened; sweep creates the alert once.
        Assert.Empty(await AlertsAsync(orgId));
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var evaluator = scope.ServiceProvider
                .GetRequiredService<IAnomalyEvaluator>();
            using var orgScope = tenantScope.BeginOrganization(orgId);
            var sweep = await evaluator.SweepOrganizationAsync(7, Ct);
            Assert.Equal(1, sweep.Created);
            var again = await evaluator.SweepOrganizationAsync(7, Ct);
            Assert.Equal(0, again.Created);
        }

        var alerts = await AlertsAsync(orgId);
        var alert = Assert.Single(alerts);
        Assert.Equal(MetricName.Conversions, alert.Anomaly.MetricName);
        Assert.Equal(57, alert.DayNumber);
    }
}
