using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// CI sync poisoning (2026-12-21): a SaveChanges failure inside
/// CompleteRunSuccessAsync left pending inserts tracked on the
/// scoped context; FailRunAsync reused that context, retried the
/// poisoned inserts, threw, and stranded the run Running —
/// QueueAsync then kept returning the active run and the account
/// never synced until 30-minute stale reclaim. The scheduler
/// swallowed the escape count-only, so CI showed only zero KPIs.
/// </summary>
public sealed class SyncPoisoningTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private readonly SqliteSubstituteApiFactory _factory;

    public SyncPoisoningTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FailRun_with_poisoned_context_records_failure_and_frees_account()
    {
        var harness = new SyncTestHarness(_factory);
        var (orgId, account) = await harness.CreateAccountAsync();
        var runId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();
        var date = new DateOnly(2026, 12, 1);

        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(orgId);
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            var store = scope.ServiceProvider
                .GetRequiredService<ISyncStore>();

            var run = new SyncRun
            {
                Id = runId,
                OrganizationId = orgId,
                AdAccountId = account.Id,
                FromDate = date,
                ToDate = date,
                Status = SyncRunStatus.Running,
                StartedUtc = DateTime.UtcNow,
            };
            db.SyncRuns.Add(run);
            db.Campaigns.Add(new Campaign
            {
                Id = campaignId,
                OrganizationId = orgId,
                AdAccountId = account.Id,
                Channel = Channel.Google,
                ExternalCampaignId = "poison-campaign",
                Name = "Poison",
                Status = CampaignStatus.Active,
            });
            db.DailyCampaignMetrics.Add(Metric(orgId, campaignId, date));
            await db.SaveChangesAsync(Ct);

            // Poison: pending insert violating UX_Metric_Natural,
            // exactly what a failed CompleteRunSuccessAsync leaves
            // tracked. Pre-fix, FailRunAsync's SaveChanges retried
            // it and threw, stranding the run Running.
            db.DailyCampaignMetrics.Add(Metric(orgId, campaignId, date));

            var trackedAccount = await db.AdAccounts
                .FirstAsync(a => a.Id == account.Id, Ct);
            await store.FailRunAsync(
                run, trackedAccount, "Sync failed: DbUpdateException.",
                markAccountError: false,
                AuditEntry.Create(
                    orgId, null, AuditActions.AdAccountSyncFailed,
                    account.Id.ToString(), RequestAuditContext.None,
                    ("syncRunId", runId.ToString())),
                DateTime.UtcNow, Ct);
        }

        var persisted = await harness.InOrgAsync(orgId, async db => (
            Run: await db.SyncRuns.AsNoTracking()
                .FirstAsync(r => r.Id == runId, Ct),
            Metrics: await db.DailyCampaignMetrics.CountAsync(Ct)));
        Assert.Equal(SyncRunStatus.Failed, persisted.Run.Status);
        Assert.NotNull(persisted.Run.FinishedUtc);
        // The poisoned insert never landed.
        Assert.Equal(1, persisted.Metrics);

        // Account not poisoned: next queue creates a fresh run
        // instead of returning a stranded active one.
        var queued = await harness.QueueAsync(orgId, account.Id);
        Assert.True(queued.Created);
        Assert.NotEqual(runId, queued.Run.Id);
    }

    [Fact]
    public async Task Scheduler_logs_per_org_failure_instead_of_swallowing()
    {
        var orgId = Guid.NewGuid();
        var logger = new CapturingLogger<SyncScheduler>();
        using var scope = _factory.Services.CreateScope();
        var scheduler = new SyncScheduler(
            new StubScopeFactory(new StubSyncStore(orgId)),
            scope.ServiceProvider.GetRequiredService<ITenantScope>(),
            new SyncOptions(),
            TimeProvider.System,
            anomalyOptions: null,
            logger: logger);

        var report = await scheduler.RunTickAsync(Ct);

        Assert.Equal(1, report.Failed);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains(orgId.ToString(), entry.Message);
        Assert.NotNull(entry.Exception);
    }

    private static DailyCampaignMetric Metric(
        Guid orgId, Guid campaignId, DateOnly date) => new()
    {
        OrganizationId = orgId,
        CampaignId = campaignId,
        MetricDate = date,
        Spend = 100m,
        Currency = "INR",
        FxRate = 1m,
        Impressions = 1000,
        Clicks = 10,
        Conversions = 1m,
        ConversionValue = 500m,
        LoadedUtc = DateTime.UtcNow,
    };

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)>
            Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    /// <summary>Provider resolving only ISyncStore; queue/executor
    /// resolution fails, exercising the per-org catch.</summary>
    private sealed class StubScopeFactory(ISyncStore store)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new StubScope(store);

        private sealed class StubScope(ISyncStore store)
            : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type serviceType) =>
                serviceType == typeof(ISyncStore) ? store : null;

            public void Dispose()
            {
            }
        }
    }

    private sealed class StubSyncStore(Guid orgId) : ISyncStore
    {
        public Task<IReadOnlyList<Guid>> ListOrganizationIdsAsync(
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>([orgId]);

        public Task<AdAccount?> FindAccountAsync(
            Guid adAccountId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<AdAccount>> ListAccountsAsync(
            CancellationToken ct) => throw new NotImplementedException();

        public Task<string?> GetReportingCurrencyAsync(
            Guid organizationId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<SyncRun?> FindActiveRunAsync(
            Guid adAccountId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<bool> CreateQueuedRunAsync(
            SyncRun run, AuditEntry audit, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<(IReadOnlyList<SyncRun> Items, int Total)> ListRunsAsync(
            Guid adAccountId, int page, int pageSize, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<DateOnly?> LastSuccessfulToDateAsync(
            Guid adAccountId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<Guid>> ListQueuedRunIdsAsync(
            CancellationToken ct) => throw new NotImplementedException();

        public Task<SyncRun?> FindRunAsync(
            Guid syncRunId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<bool> ClaimRunAsync(
            Guid syncRunId, DateTime nowUtc, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<int> ReclaimStaleRunsAsync(
            DateTime nowUtc, TimeSpan timeout, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyDictionary<string, Guid>> UpsertCampaignsAsync(
            AdAccount account, IReadOnlyList<ChannelCampaign> campaigns,
            CancellationToken ct) => throw new NotImplementedException();

        public Task<IReadOnlyDictionary<string, Guid>> GetCampaignIdsAsync(
            Guid adAccountId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task SaveRawPageAsync(
            Guid syncRunId, IReadOnlyList<RawDailyMetric> page,
            DateTime receivedUtc, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<RawDailyMetric>> LoadRawRowsAsync(
            Guid syncRunId, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<int> CompleteRunSuccessAsync(
            SyncRun run, AdAccount account,
            IReadOnlyList<StampedMetric> rows,
            IReadOnlyDictionary<string, Guid> campaignIds,
            AuditEntry audit, DateTime finishedUtc, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task FailRunAsync(
            SyncRun run, AdAccount account, string error,
            bool markAccountError, AuditEntry audit,
            DateTime finishedUtc, CancellationToken ct) =>
            throw new NotImplementedException();

        public Task<int> PurgeRawAsync(
            DateTime cutoffUtc, CancellationToken ct) =>
            throw new NotImplementedException();
    }
}
