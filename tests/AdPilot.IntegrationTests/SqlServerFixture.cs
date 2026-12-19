using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// Real SQL Server 2022 via Testcontainers (T1 acceptance, NFR-1).
/// Setup: start container -> create empty database -> apply EF migrations
/// as the migrator (sa) -> run deploy/sql/create-logins.sql -> seed orgs
/// A and B with one row in every tenant table (as sa, which bypasses RLS).
/// Where Docker is absent (this dev VM) the fixture records why and every
/// test dynamically skips with that reason; CI runs them for real.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string DatabaseName = "AdPilotTest";
    private const string MigratorPassword = "Migrator!Passw0rd42";
    private const string AppPassword = "AppLogin!Passw0rd42";

    public static readonly Guid OrgA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    public static readonly Guid OrgB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    /// <summary>Every RLS-protected table (ITenantOwned), for looped assertions.</summary>
    public static readonly string[] TenantTables =
    [
        "AdAccount", "Anomaly", "AuditLog", "BudgetChannelLimit", "BudgetPlan",
        "Campaign", "DailyCampaignMetric", "Invitation", "RawIngestion",
        "Recommendation", "Report", "ReportToolCall", "SyncRun",
    ];

    private MsSqlContainer? _container;

    public bool Available { get; private set; }
    public string UnavailableReason { get; private set; } = "not initialized";
    public string MigratorConnectionString { get; private set; } = string.Empty;
    public string AppConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
                .Build();
            await _container.StartAsync();

            var master = new SqlConnectionStringBuilder(_container.GetConnectionString())
            {
                TrustServerCertificate = true,
                Encrypt = false,
            };
            await ExecuteAsync(master.ConnectionString,
                $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");

            master.InitialCatalog = DatabaseName;
            MigratorConnectionString = master.ConnectionString;
            AppConnectionString =
                $"Server={_container.Hostname},{_container.GetMappedPublicPort(1433)};" +
                $"Database={DatabaseName};User Id=adpilot_app;Password={AppPassword};" +
                "TrustServerCertificate=True;Encrypt=False";

            // Migrations on the empty database, as the migrator login.
            var options = new DbContextOptionsBuilder<AdPilotDbContext>()
                .UseSqlServer(MigratorConnectionString)
                .Options;
            await using (var context = new AdPilotDbContext(options))
            {
                await context.Database.MigrateAsync();
            }

            await RunCreateLoginsScriptAsync();
            await SeedAsync();
            Available = true;
        }
        catch (Exception ex)
        {
            // No Docker here -> tests skip with this reason, never fake-pass.
            Available = false;
            UnavailableReason =
                $"SQL Server Testcontainer unavailable ({ex.GetType().Name}: {ex.Message}). " +
                "Requires Docker; runs in CI.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>Opens an app-login connection, optionally pinned to a tenant.</summary>
    public async Task<SqlConnection> OpenAppConnectionAsync(Guid? organizationId)
    {
        var connection = new SqlConnection(AppConnectionString);
        await connection.OpenAsync();
        if (organizationId is not null)
        {
            await using var command = new SqlCommand(
                "EXEC sp_set_session_context @key = N'OrganizationId', " +
                "@value = @org, @read_only = 1;",
                connection);
            command.Parameters.AddWithValue("@org", organizationId.Value);
            await command.ExecuteNonQueryAsync();
        }

        return connection;
    }

    public static async Task ExecuteAsync(
        string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteOnAsync(connection, sql, parameters);
    }

    public static async Task ExecuteOnAsync(
        SqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public static async Task<int> ScalarIntAsync(
        SqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task RunCreateLoginsScriptAsync()
    {
        var script = await File.ReadAllTextAsync(
            Path.Combine(FindRepoRoot(), "deploy", "sql", "create-logins.sql"));
        script = script
            .Replace("$(AdPilotMigratorPassword)", MigratorPassword)
            .Replace("$(AdPilotAppPassword)", AppPassword)
            .Replace("USE [AdPilot];", $"USE [{DatabaseName}];");
        foreach (var batch in script.Split(
                     "\nGO", StringSplitOptions.RemoveEmptyEntries))
        {
            var sql = batch.Trim();
            if (sql.Length > 0)
            {
                await ExecuteAsync(MigratorConnectionString, sql);
            }
        }
    }

    private async Task SeedAsync()
    {
        await ExecuteAsync(MigratorConnectionString,
            "INSERT INTO dbo.AppUser (Id, Email, PasswordHash, DisplayName, CreatedUtc) " +
            "VALUES ('cccccccc-cccc-cccc-cccc-cccccccccccc', 'seed@example.com', " +
            "'hash', 'Seed User', SYSUTCDATETIME());");
        // One full parent chain per org so every tenant table has a row.
        // Ids are org-prefixed: A = aaaa..., B = bbbb... with a suffix digit.
        foreach (var (org, prefix) in new[] { (OrgA, "a"), (OrgB, "b") })
        {
            string Id(string suffix) =>
                $"'{prefix}{prefix}{prefix}{prefix}{prefix}{prefix}{prefix}{prefix}-" +
                $"{prefix}{prefix}{prefix}{prefix}-{prefix}{prefix}{prefix}{prefix}-" +
                $"{prefix}{prefix}{prefix}{prefix}-{prefix}{prefix}{prefix}{prefix}" +
                $"{prefix}{prefix}{prefix}{prefix}{prefix}{prefix}{prefix}{suffix}'";
            var o = $"'{org}'";
            var sql = $"""
                INSERT INTO dbo.Organization (Id, Name, ReportingCurrency, Sensitivity, CreatedUtc)
                VALUES ({o}, 'Org {prefix.ToUpperInvariant()}', 'INR', 'Medium', SYSUTCDATETIME());
                INSERT INTO dbo.Invitation (Id, OrganizationId, Email, Role, TokenHash, ExpiresUtc)
                VALUES ({Id("1")}, {o}, 'invite@{prefix}.example', 'Viewer', 'hash', DATEADD(day, 7, SYSUTCDATETIME()));
                INSERT INTO dbo.AuditLog (Id, OrganizationId, Action, Target, CreatedUtc)
                VALUES ({Id("2")}, {o}, 'seed', 'fixture', SYSUTCDATETIME());
                INSERT INTO dbo.AdAccount (Id, OrganizationId, Channel, ExternalAccountId, DisplayName, Currency, EncryptedCredential, Status)
                VALUES ({Id("3")}, {o}, 'Google', 'ext-{prefix}', 'Seed account', 'INR', 'ciphertext', 'Connected');
                INSERT INTO dbo.SyncRun (Id, OrganizationId, AdAccountId, FromDate, ToDate, Status, StartedUtc, RowsUpserted)
                VALUES ({Id("4")}, {o}, {Id("3")}, '2026-12-01', '2026-12-07', 'Succeeded', SYSUTCDATETIME(), 7);
                INSERT INTO dbo.RawIngestion (Id, OrganizationId, SyncRunId, PayloadJson, ReceivedUtc)
                VALUES ({Id("5")}, {o}, {Id("4")}, '[]', SYSUTCDATETIME());
                INSERT INTO dbo.Campaign (Id, OrganizationId, AdAccountId, Channel, ExternalCampaignId, Name, Status)
                VALUES ({Id("6")}, {o}, {Id("3")}, 'Google', 'camp-{prefix}', 'Seed campaign', 'Active');
                INSERT INTO dbo.DailyCampaignMetric (OrganizationId, CampaignId, MetricDate, Spend, Currency, FxRate, Impressions, Clicks, Conversions, ConversionValue, SyncRunId)
                VALUES ({o}, {Id("6")}, '2026-12-07', 1000, 'INR', 1, 10000, 500, 25, 5000, {Id("4")});
                INSERT INTO dbo.Anomaly (Id, OrganizationId, CampaignId, MetricName, MetricDate, Observed, Expected, Score, Severity, Status, Explanation)
                VALUES ({Id("7")}, {o}, {Id("6")}, 'Spend', '2026-12-07', 3000, 1000, 7.4, 'High', 'Open', 'Seed anomaly');
                INSERT INTO dbo.BudgetPlan (Id, OrganizationId, PeriodStart, PeriodEnd, TotalBudget)
                VALUES ({Id("8")}, {o}, '2026-12-01', '2026-12-31', 100000);
                INSERT INTO dbo.BudgetChannelLimit (PlanId, OrganizationId, Channel, MinAmount, MaxAmount)
                VALUES ({Id("8")}, {o}, 'Google', 10000, 80000);
                INSERT INTO dbo.Recommendation (Id, OrganizationId, PlanId, FromChannel, ToChannel, Amount, ExpectedImpactLow, ExpectedImpactHigh, Reason, Status)
                VALUES ({Id("9")}, {o}, {Id("8")}, 'Meta', 'Google', 5000, 100, 900, 'Seed reason', 'Pending');
                INSERT INTO dbo.Report (Id, OrganizationId, RequestedBy, Prompt, FromDate, ToDate, Status, CreatedUtc)
                VALUES ({Id("a")}, {o}, 'cccccccc-cccc-cccc-cccc-cccccccccccc', 'Seed prompt', '2026-12-01', '2026-12-07', 'Completed', SYSUTCDATETIME());
                INSERT INTO dbo.ReportToolCall (Id, OrganizationId, ReportId, ToolName, ArgumentsJson, ResultHash, RowCount, LatencyMs, CreatedUtc)
                VALUES ({Id("b")}, {o}, {Id("a")}, 'get_performance_summary', '[]', 'hash', 2, 120, SYSUTCDATETIME());
                """;
            await ExecuteAsync(MigratorConnectionString, sql);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "adpilot.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
               ?? throw new InvalidOperationException("adpilot.sln not found.");
    }
}
