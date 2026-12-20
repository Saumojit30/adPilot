using System.Security.Cryptography;
using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Seed;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.Identity;
using AdPilot.Infrastructure.Ingestion;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T6 acceptance against real SQL Server + RLS (design §8, task 7.3):
/// sync upsert/health/audit under RLS as the app login, cross-tenant
/// invisibility, filtered unique index + claim under concurrency,
/// migration shape (Queued + index), audit append-only grant for the
/// sync actions, Worker per-org loop over seeded orgs. Skips with
/// reason where Docker is absent; CI runs them for real.
/// </summary>
public sealed class IngestionIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private static readonly string CredentialKey =
        Convert.ToBase64String(SHA256.HashData(
            "t6-integration-test-key"u8.ToArray()));

    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    private ServiceProvider BuildServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] =
                    "integration-test-signing-key-0123456789abcdef",
                ["Connectors:CredentialEncryptionKey"] = CredentialKey,
            })
            .Build();
        var services = new ServiceCollection();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(fixture.AppConnectionString));
        services.AddAdPilotMembershipAccess();
        services.AddAdPilotConnectors(configuration, isDevelopment: true);
        services.AddAdPilotSeed(configuration, isDevelopment: true);
        services.AddAdPilotIdentity(configuration, isDevelopment: true);
        services.AddAdPilotIngestion(configuration);
        return services.BuildServiceProvider();
    }

    /// <summary>Fresh org per test: UX_AdAccount_External is per-org.</summary>
    private async Task<(Guid OrgId, Guid AccountId, Guid RunId)>
        CreateAndQueueAsync(ServiceProvider services)
    {
        var orgId = Guid.NewGuid();
        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Organizations.Add(new Organization
        {
            Id = orgId,
            Name = $"T6 Org {orgId:N}",
            ReportingCurrency = "INR",
            Sensitivity = Sensitivity.Medium,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var protector = scope.ServiceProvider
            .GetRequiredService<ICredentialProtector>();
        var account = new AdAccount
        {
            Id = Guid.NewGuid(),
            OrganizationId = orgId,
            Channel = Channel.Google,
            ExternalAccountId = "seed-org-a-google",
            DisplayName = "T6 RLS account",
            Currency = "INR",
            EncryptedCredential = protector.Protect(
                "seed-credential-org-a-google", orgId, Channel.Google,
                "seed-org-a-google"),
            Status = AdAccountStatus.Connected,
        };
        db.AdAccounts.Add(account);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var queue = scope.ServiceProvider.GetRequiredService<SyncQueueService>();
        var to = new DateOnly(2026, 12, 19);
        var result = await queue.QueueAsync(
            account.Id, to.AddDays(-59), to, actorUserId: null,
            RequestAuditContext.None, trigger: "manual",
            TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.Detail);
        return (orgId, account.Id, result.Value!.Run.Id);
    }

    [Fact]
    public async Task Sync_upsert_health_audit_under_rls_cross_tenant_invisible()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        await using var services = BuildServices();
        var (orgId, accountId, runId) = await CreateAndQueueAsync(services);

        using (var scope = services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(
                orgId);
            var executor = scope.ServiceProvider
                .GetRequiredService<SyncExecutor>();
            var result = await executor.ExecuteRunAsync(runId, ct);
            Assert.Equal(SyncExecutionOutcome.Succeeded, result.Outcome);
            Assert.Equal(360, result.RowsUpserted);

            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            Assert.Equal(360, await db.DailyCampaignMetrics.CountAsync(
                m => m.SyncRunId == runId, ct));
            var account = await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == accountId, ct);
            Assert.NotNull(account.LastSyncUtc);
            Assert.Null(account.LastError);
            Assert.True(await db.AuditLogs.AsNoTracking().AnyAsync(
                a => a.Action == AuditActions.AdAccountSyncSucceeded
                     && a.Target == accountId.ToString(), ct));
        }

        // Cross-tenant: run, metrics and audit invisible under Org B.
        using (var scope = services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(
                SqlServerFixture.OrgB);
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            Assert.Equal(0, await db.SyncRuns.CountAsync(r => r.Id == runId, ct));
            Assert.Equal(0, await db.DailyCampaignMetrics.CountAsync(
                m => m.SyncRunId == runId, ct));
            Assert.Equal(0, await db.AuditLogs.CountAsync(
                a => a.Target == accountId.ToString(), ct));
        }
    }

    [Fact]
    public async Task Concurrent_queue_and_claim_one_active_run_index()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        await using var services = BuildServices();
        var (orgId, accountId, runId) = await CreateAndQueueAsync(services);

        // Second active run insert for the same account is rejected by
        // UX_SyncRun_ActivePerAccount at the database level.
        using (var scope = services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(
                orgId);
            var store = scope.ServiceProvider.GetRequiredService<ISyncStore>();
            var duplicate = new SyncRun
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                AdAccountId = accountId,
                FromDate = new DateOnly(2026, 12, 1),
                ToDate = new DateOnly(2026, 12, 7),
                Status = SyncRunStatus.Queued,
                StartedUtc = DateTime.UtcNow,
            };
            var created = await store.CreateQueuedRunAsync(
                duplicate,
                AuditEntry.Create(
                    orgId, null,
                    AuditActions.AdAccountSyncRequested,
                    accountId.ToString(), RequestAuditContext.None),
                ct);
            Assert.False(created);

            // Claim race: first claim wins, second updates zero rows.
            Assert.True(await store.ClaimRunAsync(runId, DateTime.UtcNow, ct));
            Assert.False(await store.ClaimRunAsync(runId, DateTime.UtcNow, ct));
        }
    }

    [Fact]
    public async Task Migration_queued_status_and_active_index_exist()
    {
        RequireDatabase();
        await using var connection =
            new SqlConnection(fixture.MigratorConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        await using var indexCommand = connection.CreateCommand();
        indexCommand.CommandText =
            "SELECT COUNT(*) FROM sys.indexes " +
            "WHERE name = 'UX_SyncRun_ActivePerAccount' AND is_unique = 1 " +
            "AND has_filter = 1";
        Assert.Equal(1, (int)(await indexCommand.ExecuteScalarAsync(
            TestContext.Current.CancellationToken))!);

        await using var checkCommand = connection.CreateCommand();
        checkCommand.CommandText =
            "SELECT definition FROM sys.check_constraints " +
            "WHERE name = 'CK_SyncRun_Status'";
        var definition = (string)(await checkCommand.ExecuteScalarAsync(
            TestContext.Current.CancellationToken))!;
        Assert.Contains("Queued", definition);
    }

    [Fact]
    public async Task Audit_append_only_grant_covers_sync_actions()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        await using var services = BuildServices();
        var (orgId, accountId, runId) = await CreateAndQueueAsync(services);
        _ = runId;

        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        var auditRow = await db.AuditLogs
            .FirstAsync(
                a => a.Action == AuditActions.AdAccountSyncRequested
                     && a.Target == accountId.ToString(), ct);
        auditRow.Action = "tampered";
        // App login has INSERT+SELECT only on AuditLog (T1 grant).
        await Assert.ThrowsAsync<DbUpdateException>(
            () => db.SaveChangesAsync(ct));
    }

    [Fact]
    public async Task Worker_loop_syncs_seeded_orgs_per_org_scope()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        await using var services = BuildServices();
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISeedService>()
                .RunAsync(ct);
        }

        var scheduler = services.GetRequiredService<SyncScheduler>();
        var report = await scheduler.RunTickAsync(ct);
        Assert.True(report.Succeeded >= 6, $"succeeded={report.Succeeded}");

        using var verifyScope = services.CreateScope();
        var tenantScope = verifyScope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = verifyScope.ServiceProvider
            .GetRequiredService<AdPilotDbContext>();
        var demoOrgs = await db.Organizations.AsNoTracking()
            .Where(o => o.Name == "Org A" || o.Name == "Org B" || o.Name == "Org C").ToListAsync(ct);
        Assert.Equal(3, demoOrgs.Count);
        foreach (var org in demoOrgs)
        {
            using var orgScope = tenantScope.BeginOrganization(org.Id);
            Assert.Equal(720, await db.DailyCampaignMetrics.CountAsync(ct));
        }
    }
}
