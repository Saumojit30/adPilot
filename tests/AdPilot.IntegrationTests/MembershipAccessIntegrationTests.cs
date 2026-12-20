using System.Security.Cryptography;
using System.Text;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Identity;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T4 acceptance against real SQL Server + RLS (design §9, tasks 8.2):
/// invitation accept under server-set org context vs user-only BLOCK,
/// invitation invisibility before context, audit append-only grant +
/// cross-tenant invisibility, filtered pending index, last-Owner
/// concurrent-demotion race, T4 migration shape. Skips with reason
/// where Docker is absent (this dev VM); CI runs them for real.
/// Local SQLite tests prove none of this.
/// </summary>
public sealed class MembershipAccessIntegrationTests(SqlServerFixture fixture)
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

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))
            .ToLowerInvariant();

    [Fact]
    public async Task Accept_under_server_set_org_context_succeeds_and_audits()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var email = $"t4-accept-{Guid.NewGuid():N}@example.com";
        var userId = Guid.NewGuid();
        var invitationId = Guid.NewGuid();
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var hash = Hash(token);

        await SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
            "INSERT INTO dbo.AppUser (Id, Email, PasswordHash, DisplayName, CreatedUtc) " +
            "VALUES (@user, @email, 'hash', 'T4 Accept', SYSUTCDATETIME());" +
            "INSERT INTO dbo.Invitation " +
            "(Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc) VALUES " +
            "(@invitation, @org, @email, 'Analyst', @hash, DATEADD(day, 7, SYSUTCDATETIME()));" +
            "INSERT INTO dbo.InvitationTokenIndex " +
            "(TokenHash, InvitationId, OrganizationId, ExpiresUtc) VALUES " +
            "(@hash, @invitation, @org, DATEADD(day, 7, SYSUTCDATETIME()));",
            ("@user", userId), ("@email", email),
            ("@invitation", invitationId), ("@org", SqlServerFixture.OrgA),
            ("@hash", hash));

        // Invitation row is invisible with no tenant context (org-only
        // FILTER), while the hash-only index resolves.
        await using (var anonymous = await fixture.OpenAppConnectionAsync(null))
        {
            Assert.Equal(0, await SqlServerFixture.ScalarIntAsync(anonymous,
                "SELECT COUNT(*) FROM dbo.Invitation WHERE Id = @id",
                ("@id", invitationId)));
            Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(anonymous,
                "SELECT COUNT(*) FROM dbo.InvitationTokenIndex WHERE TokenHash = @hash",
                ("@hash", hash)));
        }

        var tenant = new AmbientTenantContext();
        await using var db = CreateDb(tenant);
        var bootstrap = new MembershipBootstrapQueries(
            db, tenant, new EfAuditWriter(db, TimeProvider.System));

        var info = await bootstrap.FindInvitationByTokenHashAsync(hash, ct);
        Assert.NotNull(info);
        Assert.Equal(SqlServerFixture.OrgA, info!.OrganizationId);
        Assert.Equal(Role.Analyst, info.Role);

        var now = DateTime.UtcNow;
        var outcome = await bootstrap.AcceptInvitationAsync(
            new AcceptInvitationCommand(
                hash, userId, email, now,
                AuditEntry.Create(
                    SqlServerFixture.OrgA, userId,
                    AuditActions.InvitationAccepted, invitationId.ToString(),
                    RequestAuditContext.None),
                AuditEntry.Create(
                    SqlServerFixture.OrgA, userId,
                    AuditActions.InvitationAcceptDenied, invitationId.ToString(),
                    RequestAuditContext.None)),
            ct);
        Assert.Equal(AcceptInvitationOutcome.Accepted, outcome);

        await using var verify = new SqlConnection(fixture.MigratorConnectionString);
        await verify.OpenAsync(ct);
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(verify,
            "SELECT COUNT(*) FROM dbo.Membership " +
            "WHERE UserId = @user AND OrganizationId = @org AND Role = 'Analyst'",
            ("@user", userId), ("@org", SqlServerFixture.OrgA)));
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(verify,
            "SELECT COUNT(*) FROM dbo.Invitation " +
            "WHERE Id = @id AND AcceptedUtc IS NOT NULL",
            ("@id", invitationId)));
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(verify,
            "SELECT COUNT(*) FROM dbo.AuditLog WHERE OrganizationId = @org " +
            "AND Action = 'invitation.accepted' AND Target = @target",
            ("@org", SqlServerFixture.OrgA),
            ("@target", invitationId.ToString())));

        // The same membership write under user-only context is BLOCKed:
        // accept's server-set org context is the only sanctioned path.
        await using var userOnly = await fixture.OpenAppConnectionAsync(
            organizationId: null, userId: Guid.NewGuid());
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(userOnly,
                "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
                "VALUES (@user, @org, 'Owner')",
                ("@user", Guid.NewGuid()), ("@org", SqlServerFixture.OrgA)));
    }

    [Fact]
    public async Task Audit_log_is_append_only_and_tenant_scoped()
    {
        RequireDatabase();
        // Seeded Org A audit row id (fixture: aaaa...2).
        var seededAuditId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa2");

        await using var orgA = await fixture.OpenAppConnectionAsync(
            SqlServerFixture.OrgA, SqlServerFixture.SeedUser);
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(orgA,
            "SELECT COUNT(*) FROM dbo.AuditLog WHERE Id = @id",
            ("@id", seededAuditId)));
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(orgA,
                "UPDATE dbo.AuditLog SET Action = 'tampered' WHERE Id = @id",
                ("@id", seededAuditId)));
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(orgA,
                "DELETE FROM dbo.AuditLog WHERE Id = @id",
                ("@id", seededAuditId)));

        await using var orgB = await fixture.OpenAppConnectionAsync(
            SqlServerFixture.OrgB, SqlServerFixture.OtherUser);
        Assert.Equal(0, await SqlServerFixture.ScalarIntAsync(orgB,
            "SELECT COUNT(*) FROM dbo.AuditLog WHERE Id = @id",
            ("@id", seededAuditId)));
    }

    [Fact]
    public async Task Filtered_index_rejects_second_pending_invitation()
    {
        RequireDatabase();
        var email = $"t4-pending-{Guid.NewGuid():N}@example.com";
        await SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
            "INSERT INTO dbo.Invitation " +
            "(Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc) VALUES " +
            "(@id, @org, @email, 'Viewer', @hash, DATEADD(day, 7, SYSUTCDATETIME()))",
            ("@id", Guid.NewGuid()), ("@org", SqlServerFixture.OrgA),
            ("@email", email), ("@hash", Hash(Guid.NewGuid().ToString())));

        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
                "INSERT INTO dbo.Invitation " +
                "(Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc) VALUES " +
                "(@id, @org, @email, 'Viewer', @hash, DATEADD(day, 7, SYSUTCDATETIME()))",
                ("@id", Guid.NewGuid()), ("@org", SqlServerFixture.OrgA),
                ("@email", email), ("@hash", Hash(Guid.NewGuid().ToString()))));

        // Once revoked, the filter no longer blocks a fresh invitation.
        await SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
            "UPDATE dbo.Invitation SET RevokedUtc = SYSUTCDATETIME() " +
            "WHERE OrganizationId = @org AND Email = @email",
            ("@org", SqlServerFixture.OrgA), ("@email", email));
        await SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
            "INSERT INTO dbo.Invitation " +
            "(Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc) VALUES " +
            "(@id, @org, @email, 'Viewer', @hash, DATEADD(day, 7, SYSUTCDATETIME()))",
            ("@id", Guid.NewGuid()), ("@org", SqlServerFixture.OrgA),
            ("@email", email), ("@hash", Hash(Guid.NewGuid().ToString())));
    }

    [Fact]
    public async Task Concurrent_owner_demotions_leave_at_least_one_owner()
    {
        RequireDatabase();
        var ct = TestContext.Current.CancellationToken;
        var orgId = Guid.NewGuid();
        var owner1 = Guid.NewGuid();
        var owner2 = Guid.NewGuid();
        await SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
            "INSERT INTO dbo.Organization " +
            "(Id, Name, ReportingCurrency, Sensitivity, CreatedUtc) VALUES " +
            "(@org, 'Race Org', 'INR', 'Medium', SYSUTCDATETIME());" +
            "INSERT INTO dbo.AppUser (Id, Email, PasswordHash, DisplayName, CreatedUtc) VALUES " +
            "(@o1, @e1, 'hash', 'Owner One', SYSUTCDATETIME()), " +
            "(@o2, @e2, 'hash', 'Owner Two', SYSUTCDATETIME());" +
            "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) VALUES " +
            "(@o1, @org, 'Owner'), (@o2, @org, 'Owner');",
            ("@org", orgId), ("@o1", owner1), ("@o2", owner2),
            ("@e1", $"race1-{Guid.NewGuid():N}@example.com"),
            ("@e2", $"race2-{Guid.NewGuid():N}@example.com"));

        async Task<MemberMutationOutcome> DemoteAsync(Guid actor, Guid target)
        {
            var tenant = new AmbientTenantContext();
            await using var db = CreateDb(tenant);
            var store = new EfMembershipAccessStore(
                db, new EfAuditWriter(db, TimeProvider.System));
            using var scope = tenant.BeginOrganization(orgId, actor, Role.Owner);
            return await store.ChangeMemberRoleAsync(
                orgId, target, Role.Admin,
                AuditEntry.Create(
                    orgId, actor, AuditActions.MemberRoleChanged,
                    target.ToString(), RequestAuditContext.None),
                ct);
        }

        var outcomes = await Task.WhenAll(
            Task.Run(() => DemoteAsync(owner1, owner2), ct),
            Task.Run(() => DemoteAsync(owner2, owner1), ct));

        await using var verify = new SqlConnection(fixture.MigratorConnectionString);
        await verify.OpenAsync(ct);
        var owners = await SqlServerFixture.ScalarIntAsync(verify,
            "SELECT COUNT(*) FROM dbo.Membership " +
            "WHERE OrganizationId = @org AND Role = 'Owner'",
            ("@org", orgId));
        Assert.True(owners >= 1, $"Expected at least one Owner, found {owners}.");
        Assert.Contains(MemberMutationOutcome.Done, outcomes);
        Assert.Contains(MemberMutationOutcome.LastOwner, outcomes);
    }

    [Fact]
    public async Task T4_migration_shape_applied()
    {
        RequireDatabase();
        await using var connection = new SqlConnection(fixture.MigratorConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_NAME = 'RefreshToken' AND COLUMN_NAME = 'OrganizationId'"));
        Assert.Equal(2, await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS " +
            "WHERE TABLE_NAME = 'Invitation' " +
            "AND COLUMN_NAME IN ('RevokedUtc', 'InvitedByUserId')"));
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM sys.tables WHERE name = 'InvitationTokenIndex'"));
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM sys.indexes WHERE name = 'UX_Invitation_Pending'"));
        Assert.Equal(1, await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM __EFMigrationsHistory " +
            "WHERE MigrationId LIKE '%T4RolesInvitationsAudit'"));
    }
}
