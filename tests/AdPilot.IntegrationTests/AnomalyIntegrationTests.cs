using System.Security.Cryptography;
using AdPilot.Application.Anomalies;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Analytics;
using AdPilot.Infrastructure.Anomalies;
using AdPilot.Infrastructure.Connectors;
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
/// T10 acceptance against real SQL Server + RLS (design §5/§7, task
/// 5.2): dedupe unique index + concurrent evaluation yields one row,
/// cross-tenant invisibility of alerts and detector input, migration
/// shape (UX_Anomaly_Dedupe + SnoozedUntilUtc). Skips with reason
/// where Docker is absent; CI runs them for real.
/// </summary>
public sealed class AnomalyIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private static readonly string CredentialKey =
        Convert.ToBase64String(SHA256.HashData(
            "t10-integration-test-key"u8.ToArray()));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        services.AddLogging();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(fixture.AppConnectionString));
        services.AddAdPilotMembershipAccess();
        services.AddAdPilotConnectors(configuration, isDevelopment: true);
        services.AddAdPilotIngestion(configuration);
        services.AddAdPilotAnalytics(configuration);
        services.AddAdPilotAnomalies(configuration);
        return services.BuildServiceProvider();
    }

    /// <summary>Fresh org with one campaign: 30 stable days + day-31 spike.</summary>
    private async Task<(Guid OrgId, Guid AccountId, DateOnly From, DateOnly To)>
        SeedSpikeAsync(ServiceProvider services)
    {
        var orgId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();
        var start = new DateOnly(2026, 10, 1);
        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Organizations.Add(new Organization
        {
            Id = orgId, Name = $"T10 Org {orgId:N}",
            ReportingCurrency = "INR", Sensitivity = Sensitivity.Medium,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        using var orgScope = tenantScope.BeginOrganization(orgId);
        db.AdAccounts.Add(new AdAccount
        {
            Id = accountId, OrganizationId = orgId, Channel = Channel.Google,
            ExternalAccountId = $"t10-{orgId:N}", DisplayName = "T10",
            Currency = "INR", EncryptedCredential = "v1:test",
            Status = AdAccountStatus.Connected,
        });
        db.Campaigns.Add(new Campaign
        {
            Id = campaignId, OrganizationId = orgId, AdAccountId = accountId,
            Channel = Channel.Google, ExternalCampaignId = "t10-campaign",
            Name = "Brand Search", Status = CampaignStatus.Active,
        });
        for (var i = 0; i < 31; i++)
        {
            var wobble = 1m + ((i % 5) - 2) * 0.01m;
            db.DailyCampaignMetrics.Add(new DailyCampaignMetric
            {
                OrganizationId = orgId, CampaignId = campaignId,
                MetricDate = start.AddDays(i),
                Spend = i == 30 ? 1260m : 420m * wobble,
                Currency = "INR", FxRate = 1m,
                Impressions = 30_000, Clicks = (long)(540 * wobble),
                Conversions = 25m * wobble, ConversionValue = 1000m,
                LoadedUtc = DateTime.UtcNow,
            });
        }

        await db.SaveChangesAsync(Ct);
        return (orgId, accountId, start, start.AddDays(30));
    }

    [Fact]
    public async Task Concurrent_evaluation_yields_one_row_under_rls()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var (orgId, accountId, from, to) = await SeedSpikeAsync(services);

        async Task<AnomalyEvaluationReport> EvaluateAsync()
        {
            using var scope = services.CreateScope();
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var evaluator = scope.ServiceProvider
                .GetRequiredService<IAnomalyEvaluator>();
            using var orgScope = tenantScope.BeginOrganization(orgId);
            return await evaluator.EvaluateAccountAsync(
                orgId, accountId, from, to, Ct);
        }

        var reports = await Task.WhenAll(
            Task.Run(EvaluateAsync, Ct), Task.Run(EvaluateAsync, Ct));
        Assert.Equal(1, reports.Sum(r => r.Created));

        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var anomaly = await db.Anomalies.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(MetricName.Spend, anomaly.MetricName);
        Assert.Equal(Severity.High, anomaly.Severity);
    }

    [Fact]
    public async Task Alerts_and_detector_input_invisible_across_tenants()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var (orgId, accountId, from, to) = await SeedSpikeAsync(services);
        using (var scope = services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var evaluator = scope.ServiceProvider
                .GetRequiredService<IAnomalyEvaluator>();
            using var orgScope = tenantScope.BeginOrganization(orgId);
            var report = await evaluator.EvaluateAccountAsync(
                orgId, accountId, from, to, Ct);
            Assert.Equal(1, report.Created);
        }

        // Another org sees no alerts and its sweep finds nothing:
        // detector input is tenant-filtered + RLS-protected.
        var otherOrgId = Guid.NewGuid();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            db.Organizations.Add(new Organization
            {
                Id = otherOrgId, Name = $"T10 Other {otherOrgId:N}",
                ReportingCurrency = "INR", Sensitivity = Sensitivity.Medium,
                CreatedUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        using (var scope = services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            var evaluator = scope.ServiceProvider
                .GetRequiredService<IAnomalyEvaluator>();
            using var orgScope = tenantScope.BeginOrganization(otherOrgId);
            Assert.Equal(0, await db.Anomalies.CountAsync(Ct));
            var sweep = await evaluator.SweepOrganizationAsync(31, Ct);
            Assert.Equal(0, sweep.Created);
            Assert.Equal(0, await db.Anomalies.CountAsync(Ct));
        }
    }

    [Fact]
    public async Task Migration_shape_dedupe_index_and_snooze_column()
    {
        RequireDatabase();
        await using var connection =
            new SqlConnection(fixture.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sys.indexes " +
            "WHERE name = 'UX_Anomaly_Dedupe' AND is_unique = 1";
        Assert.Equal(1, (int)(await command.ExecuteScalarAsync(Ct))!);
        command.CommandText =
            "SELECT COUNT(*) FROM sys.columns " +
            "WHERE object_id = OBJECT_ID('dbo.Anomaly') " +
            "AND name = 'SnoozedUntilUtc'";
        Assert.Equal(1, (int)(await command.ExecuteScalarAsync(Ct))!);
    }
}
