using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// Fake clock: GetUtcNow is settable; timers fire immediately,
/// advancing virtual time and recording requested delays, so retry
/// backoff is asserted exactly with no real sleeps (design §7).
/// </summary>
public sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public List<TimeSpan> Delays { get; } = [];

    public override DateTimeOffset GetUtcNow() => _now;

    public void Set(DateTimeOffset now) => _now = now;

    public override ITimer CreateTimer(
        TimerCallback callback, object? state, TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = new ImmediateTimer(this, callback, state);
        // Task.Delay(delay, provider) passes dueTime here and may
        // never call Change; honour both paths.
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ImmediateTimer(
        FakeTimeProvider owner, TimerCallback callback, object? state)
        : ITimer
    {
        private int _fired;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan
                && dueTime > TimeSpan.Zero
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                lock (owner.Delays)
                {
                    owner.Delays.Add(dueTime);
                    owner._now += dueTime;
                }

                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }

            return true;
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// Direct-service harness over the SQLite substitute factory: creates
/// orgs/accounts in the DB, queues and executes syncs through the
/// real store/executor with injectable connector factory + clock.
/// SQLite proves application logic only, never RLS (CI does that).
/// </summary>
public sealed class SyncTestHarness(SqliteSubstituteApiFactory factory)
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<(Guid OrgId, AdAccount Account)> CreateAccountAsync(
        string reportingCurrency = "INR",
        Channel channel = Channel.Google,
        string externalAccountId = "seed-org-a-google",
        string credential = "seed-credential-org-a-google",
        string accountCurrency = "INR")
    {
        var orgId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        var protector = scope.ServiceProvider
            .GetRequiredService<ICredentialProtector>();
        db.Organizations.Add(new Organization
        {
            Id = orgId,
            Name = $"Org {orgId:N}",
            ReportingCurrency = reportingCurrency,
            Sensitivity = Sensitivity.Medium,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);

        var account = new AdAccount
        {
            Id = Guid.NewGuid(),
            OrganizationId = orgId,
            Channel = channel,
            ExternalAccountId = externalAccountId,
            DisplayName = "Test account",
            Currency = accountCurrency,
            EncryptedCredential = protector.Protect(
                credential, orgId, channel, externalAccountId),
            Status = AdAccountStatus.Connected,
        };
        using (tenantScope.BeginOrganization(orgId))
        {
            db.AdAccounts.Add(account);
            await db.SaveChangesAsync(Ct);
        }

        return (orgId, account);
    }

    public async Task<QueueOutcome> QueueAsync(
        Guid orgId, Guid accountId, DateOnly? from = null, DateOnly? to = null,
        TimeProvider? clock = null)
    {
        using var scope = factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var queue = clock is null
            ? scope.ServiceProvider.GetRequiredService<SyncQueueService>()
            : new SyncQueueService(
                scope.ServiceProvider.GetRequiredService<ITenantContext>(),
                scope.ServiceProvider.GetRequiredService<ISyncStore>(),
                new SyncOptions(), clock);
        var result = await queue.QueueAsync(
            accountId, from, to, actorUserId: null,
            RequestAuditContext.None, trigger: "manual", Ct);
        Assert.True(result.IsSuccess, result.Detail);
        return result.Value!;
    }

    public async Task<SyncExecutionResult> ExecuteAsync(
        Guid orgId, Guid runId,
        IChannelConnectorFactory? connectors = null,
        TimeProvider? clock = null,
        IFxRateProvider? fx = null,
        ISyncCompletionHook? hook = null)
    {
        using var scope = factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var executor = new SyncExecutor(
            scope.ServiceProvider.GetRequiredService<ITenantContext>(),
            scope.ServiceProvider.GetRequiredService<ISyncStore>(),
            connectors ?? scope.ServiceProvider
                .GetRequiredService<IChannelConnectorFactory>(),
            scope.ServiceProvider.GetRequiredService<ICredentialProtector>(),
            fx ?? scope.ServiceProvider.GetRequiredService<IFxRateProvider>(),
            hook ?? new NoOpSyncCompletionHook(),
            new SyncOptions(),
            clock ?? TimeProvider.System);
        return await executor.ExecuteRunAsync(runId, Ct);
    }

    public async Task<T> InOrgAsync<T>(
        Guid orgId, Func<AdPilotDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        return await query(db);
    }

    public static IChannelConnectorFactory FaultyFactory(
        Channel channel, MockFaultPlan faults)
    {
        IChannelConnector[] connectors =
        [
            new MockGoogleConnector(channel == Channel.Google ? faults : null),
            new MockMetaConnector(channel == Channel.Meta ? faults : null),
            new MockAmazonConnector(channel == Channel.Amazon ? faults : null),
        ];
        return new ChannelConnectorFactory(connectors);
    }
}
