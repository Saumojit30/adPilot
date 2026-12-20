using System.Security.Cryptography;
using AdPilot.Application.AdAccounts;
using AdPilot.Application.Connectors;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.AdAccounts;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.Identity;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Infrastructure.Seed;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T5 acceptance against real SQL Server + RLS (design §7, task 6.2):
/// connect/disconnect/purge under RLS, unique-index concurrent
/// duplicate, seed end-to-end + idempotent rerun, audit append-only
/// grant for the new actions. Skips with reason where Docker is
/// absent (this dev VM); CI runs them for real. Local SQLite tests
/// prove none of this.
/// </summary>
public sealed class ConnectorsIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    private AdPilotDbContext CreateDb(AmbientTenantContext tenant)
    {
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer(fixture.AppConnectionString)
            .Options;
        return new AdPilotDbContext(options, tenant);
    }

    private static AesGcmCredentialProtector Protector() =>
        new(new CredentialEncryptionOptions(
            RandomNumberGenerator.GetBytes(32), IsEphemeral: false));

    private static AuditEntry Audit(Guid org, string action, Guid target) =>
        AuditEntry.Create(
            org, SqlServerFixture.OrgAUser, action, target.ToString(),
            RequestAuditContext.None, ("channel", "Google"));

    [Fact]
    public async Task Connect_disconnect_purge_under_rls()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var externalId = $"t5-{Guid.NewGuid():N}";
        var account = new AdAccount
        {
            Id = Guid.NewGuid(),
            OrganizationId = SqlServerFixture.OrgA,
            Channel = Channel.Google,
            ExternalAccountId = externalId,
            DisplayName = "T5 RLS account",
            Currency = "INR",
            EncryptedCredential = Protector().Protect(
                "secret", SqlServerFixture.OrgA, Channel.Google, externalId),
            Status = AdAccountStatus.Connected,
        };

        var tenantA = new AmbientTenantContext();
        await using var dbA = CreateDb(tenantA);
        var storeA = new EfAdAccountStore(
            dbA, new EfAuditWriter(dbA, TimeProvider.System));
        using (tenantA.BeginOrganization(
                   SqlServerFixture.OrgA, SqlServerFixture.OrgAUser, Role.Owner))
        {
            Assert.True(await storeA.CreateAsync(
                account,
                Audit(SqlServerFixture.OrgA,
                    AuditActions.AdAccountConnected, account.Id),
                ct));
            Assert.NotNull(await storeA.FindByIdAsync(account.Id, ct));
        }

        // Cross-tenant: invisible, disconnect is NotFound (identical
        // 404 at the API), audit row invisible.
        var tenantB = new AmbientTenantContext();
        await using var dbB = CreateDb(tenantB);
        var storeB = new EfAdAccountStore(
            dbB, new EfAuditWriter(dbB, TimeProvider.System));
        using (tenantB.BeginOrganization(
                   SqlServerFixture.OrgB, SqlServerFixture.OtherUser, Role.Owner))
        {
            Assert.Null(await storeB.FindByIdAsync(account.Id, ct));
            Assert.Equal(
                DisconnectOutcome.NotFound,
                await storeB.DisconnectAsync(
                    account.Id, purge: false,
                    Audit(SqlServerFixture.OrgB,
                        AuditActions.AdAccountDisconnected, account.Id),
                    ct));
            Assert.Equal(0, await dbB.AuditLogs.AsNoTracking().CountAsync(
                a => a.Action == AuditActions.AdAccountConnected
                     && a.Target == account.Id.ToString(), ct));
        }

        using (tenantA.BeginOrganization(
                   SqlServerFixture.OrgA, SqlServerFixture.OrgAUser, Role.Owner))
        {
            Assert.Equal(
                DisconnectOutcome.Done,
                await storeA.DisconnectAsync(
                    account.Id, purge: false,
                    Audit(SqlServerFixture.OrgA,
                        AuditActions.AdAccountDisconnected, account.Id),
                    ct));
            var stored = await dbA.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == account.Id, ct);
            Assert.Equal(string.Empty, stored.EncryptedCredential);
            Assert.Equal(AdAccountStatus.Disconnected, stored.Status);

            Assert.Equal(
                DisconnectOutcome.Done,
                await storeA.DisconnectAsync(
                    account.Id, purge: true,
                    Audit(SqlServerFixture.OrgA,
                        AuditActions.AdAccountDisconnected, account.Id),
                    ct));
            Assert.Null(await storeA.FindByIdAsync(account.Id, ct));
        }
    }

    [Fact]
    public async Task Concurrent_duplicate_connect_unique_index_rejects_one()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var externalId = $"t5-race-{Guid.NewGuid():N}";

        async Task<bool> TryCreate()
        {
            var tenant = new AmbientTenantContext();
            await using var db = CreateDb(tenant);
            var store = new EfAdAccountStore(
                db, new EfAuditWriter(db, TimeProvider.System));
            using var scope = tenant.BeginOrganization(
                SqlServerFixture.OrgA, SqlServerFixture.OrgAUser, Role.Owner);
            var account = new AdAccount
            {
                Id = Guid.NewGuid(),
                OrganizationId = SqlServerFixture.OrgA,
                Channel = Channel.Meta,
                ExternalAccountId = externalId,
                DisplayName = "T5 race",
                Currency = "INR",
                EncryptedCredential = "v1:ciphertext",
                Status = AdAccountStatus.Connected,
            };
            return await store.CreateAsync(
                account,
                Audit(SqlServerFixture.OrgA,
                    AuditActions.AdAccountConnected, account.Id),
                ct);
        }

        var results = await Task.WhenAll(TryCreate(), TryCreate());
        Assert.Single(results, r => r);
        Assert.Single(results, r => !r);
    }

    [Fact]
    public async Task Seed_end_to_end_on_sql_server_and_idempotent_rerun()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;

        async Task<AdPilot.Application.Seed.SeedReport> RunSeed()
        {
            var tenant = new AmbientTenantContext();
            await using var db = CreateDb(tenant);
            var seeder = new DemoSeeder(
                db,
                new EfUserStore(db),
                new FrameworkPasswordHasher(),
                new MembershipBootstrapQueries(db, tenant),
                tenant,
                Protector(),
                new EfAuditWriter(db, TimeProvider.System),
                new SeedOptions(
                    Enabled: true, AllowNonDevelopment: false,
                    IsDevelopment: true),
                TimeProvider.System);
            return await seeder.RunAsync(ct);
        }

        await RunSeed();
        var second = await RunSeed();
        Assert.Equal(0, second.OrganizationsCreated);
        Assert.Equal(0, second.UsersCreated);
        Assert.Equal(0, second.MembershipsCreated);
        Assert.Equal(0, second.AdAccountsCreated);
        Assert.Equal(6, second.AdAccountsExisting);

        // Seeded accounts exist under RLS for their orgs; no campaign
        // or metric rows were seeded (T6 sync materializes them).
        await using var connection = await fixture.OpenAppConnectionAsync(
            SqlServerFixture.OrgA);
        Assert.True(await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.AdAccount " +
            "WHERE ExternalAccountId IN ('seed-org-a-google','seed-org-a-meta')") >= 2);
    }

    [Fact]
    public async Task Audit_append_only_grant_holds_for_new_actions()
    {
        RequireDatabase();
        await using var connection = await fixture.OpenAppConnectionAsync(
            SqlServerFixture.OrgA);
        // App login has INSERT+SELECT only on AuditLog (T1): update and
        // delete must be denied by the grant, whatever the action.
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "UPDATE dbo.AuditLog SET Action = 'tampered' " +
                "WHERE Action = 'adaccount.connected'"));
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "DELETE FROM dbo.AuditLog " +
                "WHERE Action = 'adaccount.disconnected'"));
    }
}
