using System.Text.Json;
using AdPilot.Application.Mcp;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Analytics;
using AdPilot.Infrastructure.Anomalies;
using AdPilot.Infrastructure.Mcp;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T12 SEC-2 against real SQL Server + RLS (design §9): an Org A
/// report-token call returns only Org A rows through the full
/// dispatcher (EF filter + SESSION_CONTEXT + RLS), Org B
/// recommendations are invisible, and the audit row lands in Org A.
/// Skips with reason where Docker is absent; CI runs them for real.
/// </summary>
public sealed class McpIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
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
                ["Mcp:SigningKey"] =
                    "integration-test-mcp-signing-key-0123456789abcdef",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(fixture.AppConnectionString));
        services.AddAdPilotMembershipAccess();
        services.AddAdPilotAnalytics(configuration);
        services.AddAdPilotAnomalies(configuration, registerSyncHook: false);
        services.AddAdPilotMcp(configuration, isDevelopment: false);
        return services.BuildServiceProvider();
    }

    private async Task<Guid> SeedOrgAsync(
        ServiceProvider services, decimal spend, bool withRecommendation)
    {
        var orgId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var campaignId = Guid.NewGuid();
        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Organizations.Add(new Organization
        {
            Id = orgId,
            Name = $"T12 Org {orgId:N}",
            ReportingCurrency = "INR",
            Sensitivity = Sensitivity.Medium,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);

        using var orgScope = tenantScope.BeginOrganization(orgId);
        db.AdAccounts.Add(new AdAccount
        {
            Id = accountId,
            OrganizationId = orgId,
            Channel = Channel.Google,
            ExternalAccountId = $"t12-{orgId:N}",
            DisplayName = "T12",
            Currency = "INR",
            EncryptedCredential = "v1:test",
            Status = AdAccountStatus.Connected,
            LastSyncUtc = DateTime.UtcNow,
        });
        db.Campaigns.Add(new Campaign
        {
            Id = campaignId,
            OrganizationId = orgId,
            AdAccountId = accountId,
            Channel = Channel.Google,
            ExternalCampaignId = $"t12-c-{orgId:N}",
            Name = "T12 Campaign",
            Status = CampaignStatus.Active,
        });
        db.DailyCampaignMetrics.Add(new DailyCampaignMetric
        {
            OrganizationId = orgId,
            CampaignId = campaignId,
            MetricDate = new DateOnly(2026, 12, 5),
            Spend = spend,
            Currency = "INR",
            Impressions = 1000,
            Clicks = 50,
            Conversions = 5m,
            ConversionValue = spend * 2,
            LoadedUtc = DateTime.UtcNow,
        });
        if (withRecommendation)
        {
            var planId = Guid.NewGuid();
            db.BudgetPlans.Add(new BudgetPlan
            {
                Id = planId,
                OrganizationId = orgId,
                PeriodStart = new DateOnly(2026, 12, 1),
                PeriodEnd = new DateOnly(2026, 12, 31),
                TotalBudget = 10000m,
            });
            db.Recommendations.Add(new Recommendation
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                PlanId = planId,
                FromChannel = Channel.Google,
                ToChannel = Channel.Meta,
                Amount = 777m,
                ExpectedImpactLow = 10m,
                ExpectedImpactHigh = 20m,
                Reason = "Other tenant recommendation",
                Status = RecommendationStatus.Pending,
            });
        }

        await db.SaveChangesAsync(Ct);
        return orgId;
    }

    [Fact]
    public async Task Sec2_OrgACall_ReturnsOnlyOrgA_AndAudits()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var orgA = await SeedOrgAsync(services, spend: 1000m, false);
        await SeedOrgAsync(services, spend: 9999m, withRecommendation: true);
        var reportId = Guid.NewGuid();
        var claims = new ReportTokenClaims(
            Guid.NewGuid(), orgA, Role.Analyst, reportId);

        using var scope = services.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<McpToolService>();
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"dateFrom":"2026-12-01","dateTo":"2026-12-07"}""")!;
        var outcome = await tools.CallAsync(
            claims, McpToolCatalog.PerformanceSummary, args,
            correlationId: "t12-sec2", Ct);

        Assert.False(outcome.IsError);
        var spend = outcome.Envelope!["data"]!["totals"]!["spend"]!["value"]!
            .GetValue<string>();
        Assert.Equal("1000.00", spend);

        // Org B's pending recommendation is invisible to Org A.
        var recommendations = await tools.CallAsync(
            claims, McpToolCatalog.BudgetRecommendations,
            new Dictionary<string, JsonElement>(), correlationId: null, Ct);
        Assert.False(recommendations.IsError);
        Assert.Equal(0, recommendations.Envelope!["rowCount"]!.GetValue<int>());

        // Audit rows exist in Org A with the report id.
        using var auditScope = services.CreateScope();
        var tenantScope = auditScope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = auditScope.ServiceProvider
            .GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgA);
        var rows = await db.AuditLogs
            .Where(a => a.Action == "report.tool_called")
            .ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Contains(
            reportId.ToString(), row.DetailJson ?? string.Empty));
    }
}
