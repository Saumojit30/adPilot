using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T3 acceptance against real SQL Server (design §11, tasks 7.1–7.4):
/// RLS backstopping IgnoreQueryFilters, pool-size-1 tenant switching
/// without session-context leakage, interceptor readback + read-only
/// enforcement, TenantScopedSql real query, raw cross-tenant write
/// blocked by BLOCK predicate. Skips with reason where Docker is
/// absent (this dev VM); CI runs them for real. Local SQLite tests
/// prove none of this.
/// </summary>
public sealed class TenantContextIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    private AdPilotDbContext CreateDb(
        AmbientTenantContext tenant, string? connectionString = null)
    {
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer(connectionString ?? fixture.AppConnectionString)
            .Options;
        return new AdPilotDbContext(options, tenant);
    }

    [Fact]
    public async Task IgnoreQueryFilters_still_blocked_by_rls()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var tenant = new AmbientTenantContext();
        await using var db = CreateDb(tenant);

        using (tenant.BeginOrganization(
                   SqlServerFixture.OrgA, SqlServerFixture.SeedUser, Role.Owner))
        {
            // Test code only: production IgnoreQueryFilters is
            // forbidden by architecture scan. RLS must still hide B.
            var accounts = await db.AdAccounts.IgnoreQueryFilters()
                .AsNoTracking().ToListAsync(ct);
            Assert.Single(accounts);
            Assert.Equal(SqlServerFixture.OrgA, accounts[0].OrganizationId);

            var memberships = await db.Memberships.IgnoreQueryFilters()
                .AsNoTracking().ToListAsync(ct);
            Assert.DoesNotContain(
                memberships, m => m.UserId == SqlServerFixture.OtherUser);
        }
    }

    [Fact]
    public async Task Pool_size_one_sequential_tenants_do_not_leak()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var pooled = fixture.AppConnectionString + ";Max Pool Size=1";
        var tenant = new AmbientTenantContext();

        async Task<List<AdAccount>> QueryAccountsAsync()
        {
            await using var db = CreateDb(tenant, pooled);
            return await db.AdAccounts.AsNoTracking().ToListAsync(ct);
        }

        using (tenant.BeginOrganization(
                   SqlServerFixture.OrgA, SqlServerFixture.SeedUser, Role.Owner))
        {
            var accounts = await QueryAccountsAsync();
            Assert.Single(accounts);
            Assert.Equal(SqlServerFixture.OrgA, accounts[0].OrganizationId);
        }

        using (tenant.BeginOrganization(SqlServerFixture.OrgB))
        {
            var accounts = await QueryAccountsAsync();
            Assert.Single(accounts);
            Assert.Equal(SqlServerFixture.OrgB, accounts[0].OrganizationId);

            // Membership UserId context from the Org A request must
            // not leak: Org B context only, no SeedUser union rows
            // beyond Org B's own members.
            await using var db = CreateDb(tenant, pooled);
            var memberships = await db.Memberships.AsNoTracking().ToListAsync(ct);
            Assert.All(memberships,
                m => Assert.Equal(SqlServerFixture.OrgB, m.OrganizationId));
        }

        // No tenant on the same pooled connection: zero rows.
        Assert.Empty(await QueryAccountsAsync());
        await using (var db = CreateDb(tenant, pooled))
        {
            Assert.Empty(await db.Memberships.AsNoTracking().ToListAsync(ct));
        }
    }

    [Fact]
    public async Task Interceptor_sets_both_keys_read_only()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var tenant = new AmbientTenantContext();
        await using var db = CreateDb(tenant);

        using (tenant.BeginOrganization(
                   SqlServerFixture.OrgA, SqlServerFixture.SeedUser, Role.Owner))
        {
            await db.Database.OpenConnectionAsync(ct);
            var connection = (SqlConnection)db.Database.GetDbConnection();

            await using (var readback = new SqlCommand(
                             "SELECT CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier), " +
                             "CAST(SESSION_CONTEXT(N'UserId') AS uniqueidentifier)",
                             connection))
            await using (var reader = await readback.ExecuteReaderAsync(ct))
            {
                Assert.True(await reader.ReadAsync(ct));
                Assert.Equal(SqlServerFixture.OrgA, reader.GetGuid(0));
                Assert.Equal(SqlServerFixture.SeedUser, reader.GetGuid(1));
            }

            // Read-only: in-connection change must be rejected.
            await using var tamper = new SqlCommand(
                "EXEC sp_set_session_context @key = N'OrganizationId', " +
                "@value = @org, @read_only = 0;",
                connection);
            tamper.Parameters.AddWithValue("@org", SqlServerFixture.OrgB);
            await Assert.ThrowsAsync<SqlException>(
                () => tamper.ExecuteNonQueryAsync(ct));
        }
    }

    [Fact]
    public async Task TenantScopedSql_real_query_returns_only_tenant_rows()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var tenant = new AmbientTenantContext();
        await using var db = CreateDb(tenant);
        var sql = new TenantScopedSql(db, tenant);

        using (tenant.BeginOrganization(SqlServerFixture.OrgA))
        {
            var ids = await sql.QueryAsync<Guid>(
                "SELECT Id FROM dbo.AdAccount " +
                "WHERE OrganizationId = @OrganizationId",
                ct: ct);
            Assert.Single(ids);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                sql.QueryAsync<Guid>("SELECT Id FROM dbo.AdAccount", ct: ct));
        }
    }

    [Fact]
    public async Task Raw_cross_tenant_write_blocked_by_block_predicate()
    {
        RequireDatabase();
        await using var connection = await fixture.OpenAppConnectionAsync(
            SqlServerFixture.OrgA);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "INSERT INTO dbo.AdAccount (Id, OrganizationId, Channel, " +
                "ExternalAccountId, DisplayName, Currency, " +
                "EncryptedCredential, Status) VALUES (@id, @org, 'Google', " +
                "'ext-x', 'Cross tenant', 'INR', 'ciphertext', 'Connected')",
                ("@id", Guid.NewGuid()),
                ("@org", SqlServerFixture.OrgB)));
    }
}
