using Microsoft.Data.SqlClient;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T1 acceptance (data-model.md, NFR-1): RLS isolation as the app login,
/// against real SQL Server. Skips with reason where Docker is absent.
/// </summary>
public sealed class RowLevelSecurityTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    [Fact]
    public async Task Migrations_created_schema_and_security_policy()
    {
        RequireDatabase();
        await using var connection = new SqlConnection(fixture.MigratorConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var tables = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')");
        Assert.Equal(17, tables);
        var policies = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM sys.security_policies WHERE name = 'TenantPolicy'");
        Assert.Equal(1, policies);
        // FILTER + BLOCK(insert) + BLOCK(update) for each of the 14
        // protected tables (13 org-only + Membership dual, ADR-009).
        var predicates = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM sys.security_predicates");
        Assert.Equal(42, predicates);
    }

    [Fact]
    public async Task App_login_with_context_a_sees_no_b_rows_on_any_tenant_table()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        foreach (var table in SqlServerFixture.TenantTables)
        {
            var otherOrgRows = await SqlServerFixture.ScalarIntAsync(connection,
                $"SELECT COUNT(*) FROM dbo.[{table}] WHERE OrganizationId = @org",
                ("@org", SqlServerFixture.OrgB));
            Assert.True(otherOrgRows == 0,
                $"{table}: app login in org A context saw {otherOrgRows} org B rows.");
            var ownRows = await SqlServerFixture.ScalarIntAsync(connection,
                $"SELECT COUNT(*) FROM dbo.[{table}] WHERE OrganizationId = @org",
                ("@org", SqlServerFixture.OrgA));
            Assert.True(ownRows >= 1,
                $"{table}: app login in org A context saw no org A rows.");
        }
    }

    [Fact]
    public async Task Inserting_a_b_row_under_context_a_fails()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "INSERT INTO dbo.Invitation " +
                "(Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc) VALUES " +
                "(NEWID(), @org, 'evil@example.com', 'Viewer', 'hash', " +
                "DATEADD(day, 1, SYSUTCDATETIME()))",
                ("@org", SqlServerFixture.OrgB)));
    }

    [Fact]
    public async Task Updating_a_row_to_another_tenant_fails()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "UPDATE dbo.Invitation SET OrganizationId = @org",
                ("@org", SqlServerFixture.OrgB)));
    }

    [Fact]
    public async Task No_session_context_returns_zero_rows_on_every_tenant_table()
    {
        RequireDatabase();
        await using var connection = await fixture.OpenAppConnectionAsync(null);
        foreach (var table in SqlServerFixture.TenantTables)
        {
            var rows = await SqlServerFixture.ScalarIntAsync(connection,
                $"SELECT COUNT(*) FROM dbo.[{table}]");
            Assert.True(rows == 0,
                $"{table}: no session context returned {rows} rows.");
        }
    }

    [Fact]
    public async Task Duplicate_metric_natural_key_is_rejected()
    {
        RequireDatabase();
        // As migrator (RLS bypassed): the unique key itself must reject it.
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
                "INSERT INTO dbo.DailyCampaignMetric " +
                "(OrganizationId, CampaignId, MetricDate, Spend, Currency, " +
                "Impressions, Clicks, Conversions, ConversionValue) VALUES " +
                "(@org, 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa6', '2026-12-07', " +
                "1000, 'INR', 10000, 500, 25, 5000)",
                ("@org", SqlServerFixture.OrgA)));
    }

    [Fact]
    public async Task Metric_pointing_at_another_orgs_campaign_is_rejected_by_fk()
    {
        RequireDatabase();
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
                "INSERT INTO dbo.DailyCampaignMetric " +
                "(OrganizationId, CampaignId, MetricDate, Spend, Currency, " +
                "Impressions, Clicks, Conversions, ConversionValue) VALUES " +
                "(@org, 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb6', '2026-12-08', " +
                "1000, 'INR', 10000, 500, 25, 5000)",
                ("@org", SqlServerFixture.OrgA)));
    }

    [Fact]
    public async Task App_login_cannot_update_or_delete_audit_log()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "UPDATE dbo.AuditLog SET Action = 'tampered'"));
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "DELETE FROM dbo.AuditLog"));
        // But INSERT + SELECT (append-only) work.
        await SqlServerFixture.ExecuteOnAsync(connection,
            "INSERT INTO dbo.AuditLog (Id, OrganizationId, Action, Target, CreatedUtc) " +
            "VALUES (NEWID(), @org, 'test', 'rls-suite', SYSUTCDATETIME())",
            ("@org", SqlServerFixture.OrgA));
    }

    // --- Membership dual-predicate RLS (ADR-009) ---------------------------
    // Seed: SeedUser in orgs A+B, OtherUser in B only, OrgAUser in A only.

    [Fact]
    public async Task Membership_user_context_only_sees_own_memberships_across_orgs()
    {
        RequireDatabase();
        // Login bootstrap: UserId context only, no tenant context yet.
        await using var connection = await fixture.OpenAppConnectionAsync(
            null, SqlServerFixture.SeedUser);
        var total = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership");
        Assert.Equal(2, total);
        var others = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership WHERE UserId <> @user",
            ("@user", SqlServerFixture.SeedUser));
        Assert.Equal(0, others);
    }

    [Fact]
    public async Task Membership_org_context_only_sees_that_orgs_members()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        var total = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership");
        Assert.Equal(2, total);
        var orgB = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership WHERE OrganizationId = @org",
            ("@org", SqlServerFixture.OrgB));
        Assert.Equal(0, orgB);
    }

    [Fact]
    public async Task Membership_both_contexts_see_the_union()
    {
        RequireDatabase();
        // Org A context + OtherUser (member of B only): sees org A's
        // members plus own org B row, but not SeedUser's org B row.
        await using var connection = await fixture.OpenAppConnectionAsync(
            SqlServerFixture.OrgA, SqlServerFixture.OtherUser);
        var total = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership");
        Assert.Equal(3, total);
        var seedInB = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership " +
            "WHERE UserId = @user AND OrganizationId = @org",
            ("@user", SqlServerFixture.SeedUser),
            ("@org", SqlServerFixture.OrgB));
        Assert.Equal(0, seedInB);
    }

    [Fact]
    public async Task Membership_no_context_sees_zero_rows()
    {
        RequireDatabase();
        await using var connection = await fixture.OpenAppConnectionAsync(null);
        var total = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership");
        Assert.Equal(0, total);
    }

    [Fact]
    public async Task Membership_insert_with_user_context_only_fails()
    {
        RequireDatabase();
        // User context alone must never write (self-insert as Owner).
        await using var connection = await fixture.OpenAppConnectionAsync(
            null, SqlServerFixture.OtherUser);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
                "VALUES (@user, @org, 'Owner')",
                ("@user", SqlServerFixture.OtherUser),
                ("@org", SqlServerFixture.OrgA)));
    }

    [Fact]
    public async Task Membership_insert_with_matching_org_context_succeeds()
    {
        RequireDatabase();
        // Fresh org (app-generated GUID, as in org creation) so shared
        // seed counts are untouched whatever order tests run in.
        var orgId = Guid.NewGuid();
        await SqlServerFixture.ExecuteAsync(fixture.MigratorConnectionString,
            "INSERT INTO dbo.Organization " +
            "(Id, Name, ReportingCurrency, Sensitivity, CreatedUtc) VALUES " +
            "(@org, 'Bootstrap Org', 'INR', 'Medium', SYSUTCDATETIME())",
            ("@org", orgId));
        await using var connection = await fixture.OpenAppConnectionAsync(orgId);
        await SqlServerFixture.ExecuteOnAsync(connection,
            "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
            "VALUES (@user, @org, 'Owner')",
            ("@user", SqlServerFixture.OtherUser),
            ("@org", orgId));
        var total = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM dbo.Membership");
        Assert.Equal(1, total);
    }

    [Fact]
    public async Task Membership_insert_into_other_org_under_org_context_fails()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
                "VALUES (@user, @org, 'Viewer')",
                ("@user", SqlServerFixture.OrgAUser),
                ("@org", SqlServerFixture.OrgB)));
    }

    [Fact]
    public async Task Membership_update_role_with_user_context_only_fails()
    {
        RequireDatabase();
        await using var connection = await fixture.OpenAppConnectionAsync(
            null, SqlServerFixture.SeedUser);
        await Assert.ThrowsAsync<SqlException>(() =>
            SqlServerFixture.ExecuteOnAsync(connection,
                "UPDATE dbo.Membership SET Role = 'Owner' " +
                "WHERE UserId = @user AND OrganizationId = @org",
                ("@user", SqlServerFixture.SeedUser),
                ("@org", SqlServerFixture.OrgB)));
    }

    [Fact]
    public async Task App_login_is_not_db_owner()
    {
        RequireDatabase();
        await using var connection =
            await fixture.OpenAppConnectionAsync(SqlServerFixture.OrgA);
        var isOwner = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT IS_ROLEMEMBER('db_owner')");
        Assert.Equal(0, isOwner);
    }
}
