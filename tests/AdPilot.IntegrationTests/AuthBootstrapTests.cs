using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.Identity;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T2 acceptance against real SQL Server + RLS (design.md §6): the
/// ADR-009 bootstrap paths through the real code — membership read
/// under UserId session context, create-organization write under
/// server-set OrganizationId context, refresh lifecycle on the real
/// schema. Skips with reason where Docker is absent (this dev VM);
/// CI runs them for real. Local SQLite tests prove none of this.
/// </summary>
public sealed class AuthBootstrapTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private const string Password = "Str0ng!passw0rd";

    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    private sealed record Harness(
        AdPilotDbContext Db,
        RegisterUser Register,
        LoginUser Login,
        RefreshSession Refresh,
        CreateOrganization CreateOrganization,
        MembershipBootstrapQueries Bootstrap);

    private Harness CreateHarness()
    {
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer(fixture.AppConnectionString)
            .Options;
        // T3: shared ambient tenant context, so the session-context
        // interceptor is registered on this context — these tests are
        // the regression that bootstrap paths still work with it.
        var tenant = new AmbientTenantContext();
        var db = new AdPilotDbContext(options, tenant);
        var hasher = new FrameworkPasswordHasher();
        var tokens = new JwtTokenService(new AuthOptions
        {
            Issuer = "adpilot",
            Audience = "adpilot-api",
            SigningKey = "integration-test-signing-key-0123456789abcdef",
        }, TimeProvider.System);
        var users = new EfUserStore(db);
        var refreshTokens = new EfRefreshTokenStore(db);
        var bootstrap = new MembershipBootstrapQueries(db, tenant);
        return new Harness(
            db,
            new RegisterUser(users, hasher, TimeProvider.System),
            new LoginUser(users, hasher, bootstrap, tokens, refreshTokens,
                new EfAuditWriter(db, TimeProvider.System), tenant, TimeProvider.System),
            new RefreshSession(users, bootstrap, tokens, refreshTokens, TimeProvider.System),
            new CreateOrganization(users, bootstrap, tokens, refreshTokens, TimeProvider.System),
            bootstrap);
    }

    [Fact]
    public async Task Membership_read_under_user_context_returns_exactly_own_rows()
    {
        RequireDatabase();
        var harness = CreateHarness();
        await using var db = harness.Db;
        var ct = TestContext.Current.CancellationToken;

        // SeedUser belongs to orgs A and B; the bootstrap read must see
        // exactly those two memberships and nobody else's (dual FILTER).
        var memberships = await harness.Bootstrap
            .GetMembershipsForUserAsync(SqlServerFixture.SeedUser, ct);
        Assert.Equal(2, memberships.Count);
        Assert.Contains(memberships, m => m.OrganizationId == SqlServerFixture.OrgA);
        Assert.Contains(memberships, m => m.OrganizationId == SqlServerFixture.OrgB);

        var other = await harness.Bootstrap
            .GetMembershipsForUserAsync(SqlServerFixture.OtherUser, ct);
        Assert.Single(other);
        Assert.Equal(SqlServerFixture.OrgB, other[0].OrganizationId);
    }

    [Fact]
    public async Task Register_login_create_organization_under_real_rls()
    {
        RequireDatabase();
        var harness = CreateHarness();
        await using var db = harness.Db;
        var ct = TestContext.Current.CancellationToken;
        var email = $"t2-{Guid.NewGuid():N}@example.com";

        var register = await harness.Register.ExecuteAsync(
            new RegisterRequest(email, Password, "T2 User"), ct);
        Assert.True(register.IsSuccess);

        var login = await harness.Login.ExecuteAsync(
            new LoginRequest(email, Password), RequestAuditContext.None, ct);
        Assert.True(login.IsSuccess);
        Assert.Null(login.Value!.ActiveOrganization);
        Assert.Empty(login.Value.Memberships);

        // Bootstrap write: helper sets OrganizationId context server-side
        // to the app-generated GUID, satisfying the org-only BLOCK.
        var created = await harness.CreateOrganization.ExecuteAsync(
            register.Value!.User.Id,
            new CreateOrganizationRequest("T2 Org", "INR", null), ct);
        Assert.True(created.IsSuccess);
        Assert.Equal("Owner", created.Value!.ActiveOrganization.Role);

        var relogin = await harness.Login.ExecuteAsync(
            new LoginRequest(email, Password), RequestAuditContext.None, ct);
        Assert.True(relogin.IsSuccess);
        Assert.Equal(created.Value.Organization.Id,
            relogin.Value!.ActiveOrganization!.Id);
        Assert.Single(relogin.Value.Memberships);
    }

    [Fact]
    public async Task Membership_write_under_user_context_only_is_rejected()
    {
        RequireDatabase();
        // The write side of ADR-009 through a raw app-login connection:
        // UserId context alone must never permit a membership insert
        // (no self-insert as Owner). The create-org helper above is the
        // only sanctioned write path and it sets org context itself.
        await using var connection = await fixture.OpenAppConnectionAsync(
            organizationId: null, userId: SqlServerFixture.SeedUser);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
                "VALUES (@user, @org, 'Owner')",
                ("@user", Guid.NewGuid()),
                ("@org", SqlServerFixture.OrgA)));
    }

    [Fact]
    public async Task Refresh_rotation_and_reuse_on_real_schema()
    {
        RequireDatabase();
        var harness = CreateHarness();
        await using var db = harness.Db;
        var ct = TestContext.Current.CancellationToken;
        var email = $"t2-refresh-{Guid.NewGuid():N}@example.com";

        Assert.True((await harness.Register.ExecuteAsync(
            new RegisterRequest(email, Password, "T2 Refresh"), ct)).IsSuccess);
        var login = await harness.Login.ExecuteAsync(
            new LoginRequest(email, Password), RequestAuditContext.None, ct);
        Assert.True(login.IsSuccess);
        var firstRefresh = login.Value!.RefreshToken;

        var rotated = await harness.Refresh.ExecuteAsync(
            new RefreshRequest(firstRefresh), ct);
        Assert.True(rotated.IsSuccess);

        var reuse = await harness.Refresh.ExecuteAsync(
            new RefreshRequest(firstRefresh), ct);
        Assert.False(reuse.IsSuccess);
        Assert.Equal("auth.refresh_reuse_detected", reuse.Code);

        var afterRevoke = await harness.Refresh.ExecuteAsync(
            new RefreshRequest(rotated.Value!.RefreshToken), ct);
        Assert.False(afterRevoke.IsSuccess);
    }
}
