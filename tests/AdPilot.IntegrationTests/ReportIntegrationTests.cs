using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Reports;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Infrastructure.Reports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T14 acceptance against real SQL Server + RLS (design §4/§9, task
/// 6.3): cross-tenant report invisibility under the app login,
/// unique (org, report, sequence) citation index, conditional claim
/// under concurrency yields exactly one winner, migration shape.
/// Skips with reason where Docker is absent; CI runs them for real.
/// </summary>
public sealed class ReportIntegrationTests(SqlServerFixture fixture)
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
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(fixture.AppConnectionString));
        services.AddAdPilotMembershipAccess();
        services.AddAdPilotReports(configuration);
        return services.BuildServiceProvider();
    }

    private async Task<(Guid OrgId, Guid UserId, Guid ReportId)> SeedAsync(
        ServiceProvider services)
    {
        var orgId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var reportId = Guid.NewGuid();
        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Organizations.Add(new Organization
        {
            Id = orgId, Name = $"T14 Org {orgId:N}",
            ReportingCurrency = "INR", Sensitivity = Sensitivity.Medium,
            CreatedUtc = DateTime.UtcNow,
        });
        db.AppUsers.Add(new AppUser
        {
            Id = userId, Email = $"t14-{userId:N}@example.com",
            PasswordHash = "test", DisplayName = "T14 Requester",
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        using var orgScope = tenantScope.BeginOrganization(orgId);
        db.Memberships.Add(new Membership
        {
            UserId = userId, OrganizationId = orgId, Role = Role.Analyst,
        });
        db.Reports.Add(new Report
        {
            Id = reportId, OrganizationId = orgId, RequestedBy = userId,
            Prompt = "Summarize last week",
            FromDate = new DateOnly(2026, 12, 1),
            ToDate = new DateOnly(2026, 12, 7),
            Status = ReportStatus.Queued,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        return (orgId, userId, reportId);
    }

    [Fact]
    public async Task Cross_tenant_report_invisible_under_rls()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var (orgA, _, reportId) = await SeedAsync(services);
        var (orgB, _, _) = await SeedAsync(services);

        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
        using (tenantScope.BeginOrganization(orgB))
        {
            Assert.Null(await store.FindDetailAsync(reportId, Ct));
            Assert.Null(await store.ListToolCallsAsync(reportId, Ct));
            var (items, total) = await store.ListAsync(null, 1, 25, Ct);
            Assert.Equal(1, total);
            Assert.DoesNotContain(items, i => i.Id == reportId);
            // Claim from the wrong tenant updates zero rows.
            Assert.False(await store.ClaimAsync(
                reportId, DateTime.UtcNow, Ct));
        }

        using (tenantScope.BeginOrganization(orgA))
        {
            Assert.NotNull(await store.FindDetailAsync(reportId, Ct));
        }
    }

    [Fact]
    public async Task Concurrent_claims_exactly_one_winner()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var (orgId, _, reportId) = await SeedAsync(services);

        async Task<bool> Claim()
        {
            using var scope = services.CreateScope();
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var store = scope.ServiceProvider
                .GetRequiredService<IReportStore>();
            using var orgScope = tenantScope.BeginOrganization(orgId);
            return await store.ClaimAsync(reportId, DateTime.UtcNow, Ct);
        }

        var results = await Task.WhenAll(Claim(), Claim(), Claim());
        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task Unique_sequence_index_rejects_duplicate_citation()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var (orgId, _, reportId) = await SeedAsync(services);

        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        Assert.True(await store.ClaimAsync(reportId, DateTime.UtcNow, Ct));
        var outcome = new AiGenerateOutcome(
            Completed: true,
            ContentMarkdown: "Spend [tc:1].",
            CitationsJson:
                "[{\"toolCallId\":\"1\",\"toolName\":\"get_performance_summary\"}]",
            ToolCalls:
            [
                new AiToolCallLog(
                    1, "get_performance_summary", "{}", 1, 10, "success"),
            ],
            ModelName: "fake-llm",
            PromptVersion: "report-v1",
            FailureReason: null,
            ViolationsJson: null);
        var audit = AuditEntry.Create(
            orgId, null, AuditActions.ReportCompleted,
            reportId.ToString(), RequestAuditContext.None);
        Assert.True(await store.PersistOutcomeAsync(
            reportId, outcome, DateTime.UtcNow, audit, Ct));

        // Direct duplicate insert hits UX_ReportToolCall_Org_Report_Sequence.
        db.ReportToolCalls.Add(new ReportToolCall
        {
            Id = Guid.NewGuid(), OrganizationId = orgId,
            ReportId = reportId, Sequence = 1,
            ToolName = "get_performance_summary", ArgumentsJson = "{}",
            ResultHash = "dup", RowCount = 1, LatencyMs = 1,
            Outcome = "success", CreatedUtc = DateTime.UtcNow,
        });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => db.SaveChangesAsync(Ct));
        Assert.IsType<SqlException>(ex.InnerException);
    }
}
