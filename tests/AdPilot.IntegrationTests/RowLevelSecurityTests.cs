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
        // FILTER + BLOCK(insert) + BLOCK(update) for each of 13 tenant tables.
        var predicates = await SqlServerFixture.ScalarIntAsync(connection,
            "SELECT COUNT(*) FROM sys.security_predicates");
        Assert.Equal(39, predicates);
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
