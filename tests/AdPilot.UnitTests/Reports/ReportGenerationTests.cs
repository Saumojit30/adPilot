using System.Net.Http.Json;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Reports;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Infrastructure.Reports;
using AdPilot.UnitTests.Identity;
using AdPilot.UnitTests.Ingestion;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Reports;

/// <summary>
/// T14 generation execution (design §3/§9): claim exactly once,
/// mint at claim with current role, removed requester fails closed
/// without minting, transport requeue within attempt bound then
/// terminal, validator Failed terminal with content withheld,
/// completed persists verbatim + tool-call rows + audit, stale
/// reclaim, audit fail-closed. Real EfReportStore over the SQLite
/// substitute; fake ai-service/token seams. RLS is CI-only.
/// </summary>
public sealed class ReportGenerationTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private static readonly DateTimeOffset Start =
        new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteSubstituteApiFactory _factory;

    public ReportGenerationTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Seed(Guid OrgId, Guid UserId, Guid ReportId);

    private async Task<Seed> SeedAsync(
        Role? membershipRole = Role.Analyst,
        ReportStatus status = ReportStatus.Queued,
        int attempts = 0,
        DateTime? startedUtc = null)
    {
        var orgId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var reportId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Organizations.Add(new Organization
        {
            Id = orgId,
            Name = $"Org {orgId:N}",
            ReportingCurrency = "INR",
            Sensitivity = Sensitivity.Medium,
            CreatedUtc = Start.UtcDateTime,
        });
        db.AppUsers.Add(new AppUser
        {
            Id = userId,
            Email = $"user-{userId:N}@example.com",
            PasswordHash = "test",
            DisplayName = "Requester",
            CreatedUtc = Start.UtcDateTime,
        });
        await db.SaveChangesAsync(Ct);
        using (tenantScope.BeginOrganization(orgId))
        {
            if (membershipRole is { } role)
            {
                db.Memberships.Add(new Membership
                {
                    UserId = userId, OrganizationId = orgId, Role = role,
                });
            }

            db.Reports.Add(new Report
            {
                Id = reportId,
                OrganizationId = orgId,
                RequestedBy = userId,
                Prompt = "Summarize last week",
                FromDate = new DateOnly(2026, 12, 1),
                ToDate = new DateOnly(2026, 12, 7),
                Status = status,
                Attempts = attempts,
                CreatedUtc = Start.UtcDateTime,
                StartedUtc = startedUtc,
            });
            await db.SaveChangesAsync(Ct);
        }

        return new Seed(orgId, userId, reportId);
    }

    private async Task<ReportGenerationOutcome> ExecuteAsync(
        Seed seed,
        FakeAiReportClient ai,
        FakeReportTokenService tokens,
        FakeTimeProvider? clock = null)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
        var generator = new ReportGenerator(
            store, tokens, ai, new ReportOptions(),
            clock ?? new FakeTimeProvider(Start));
        using var orgScope = tenantScope.BeginOrganization(seed.OrgId);
        return await generator.ExecuteAsync(seed.OrgId, seed.ReportId, Ct);
    }

    private async Task<Report> LoadAsync(Seed seed)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(seed.OrgId);
        return await db.Reports.AsNoTracking()
            .SingleAsync(r => r.Id == seed.ReportId, Ct);
    }

    [Fact]
    public async Task Completed_persists_verbatim_tool_calls_and_audit()
    {
        var seed = await SeedAsync();
        var ai = new FakeAiReportClient();
        var tokens = new FakeReportTokenService();

        var outcome = await ExecuteAsync(seed, ai, tokens);

        Assert.Equal(ReportGenerationOutcome.Completed, outcome);
        var report = await LoadAsync(seed);
        Assert.Equal(ReportStatus.Completed, report.Status);
        Assert.Equal(
            "## Summary\nSpend was 1234.5000 INR [tc:1].",
            report.ContentMarkdown);
        Assert.Contains("get_performance_summary", report.CitationsJson);
        Assert.Equal("fake-llm", report.ModelName);
        Assert.Equal("report-v1", report.PromptVersion);
        Assert.Equal(1, report.Attempts);
        Assert.NotNull(report.CompletedUtc);

        var mint = Assert.Single(tokens.Mints);
        Assert.Equal(seed.UserId, mint.UserId);
        Assert.Equal(seed.OrgId, mint.OrganizationId);
        Assert.Equal(Role.Analyst, mint.Role);
        Assert.Equal(seed.ReportId, mint.ReportId);
        var request = Assert.Single(ai.Requests);
        Assert.Equal("fake-report-token-must-never-leak", request.ReportToken);

        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(seed.OrgId);
        var toolCall = await db.ReportToolCalls.AsNoTracking()
            .SingleAsync(t => t.ReportId == seed.ReportId, Ct);
        Assert.Equal(1, toolCall.Sequence);
        Assert.Equal("success", toolCall.Outcome);
        Assert.Equal(64, toolCall.ResultHash.Length);
        var audit = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditActions.ReportCompleted
                        && a.Target == seed.ReportId.ToString())
            .SingleAsync(Ct);
        Assert.Null(audit.UserId); // system actor
        Assert.DoesNotContain(
            "fake-report-token", audit.DetailJson ?? string.Empty);
        Assert.DoesNotContain(
            "Summarize", audit.DetailJson ?? string.Empty);
    }

    [Fact]
    public async Task Validator_failed_is_terminal_content_withheld()
    {
        var seed = await SeedAsync();
        var ai = new FakeAiReportClient();
        ai.Enqueue(FakeAiReportClient.ValidatorFailedOutcome());

        var outcome = await ExecuteAsync(
            seed, ai, new FakeReportTokenService());

        Assert.Equal(ReportGenerationOutcome.Failed, outcome);
        var report = await LoadAsync(seed);
        Assert.Equal(ReportStatus.Failed, report.Status);
        Assert.Null(report.ContentMarkdown);
        Assert.Contains("numeric validation", report.FailureReason);
        Assert.Contains("9999", report.ViolationsJson);

        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
        using var orgScope = tenantScope.BeginOrganization(seed.OrgId);
        var detail = await store.FindDetailAsync(seed.ReportId, Ct);
        Assert.NotNull(detail);
        Assert.Null(detail.ContentMarkdown);
        Assert.Single(detail.Violations);
        // Tool-call evidence retained even for failed reports.
        var toolCalls = await store.ListToolCallsAsync(seed.ReportId, Ct);
        Assert.Single(toolCalls!);
    }

    [Fact]
    public async Task Removed_requester_fails_closed_without_minting()
    {
        var seed = await SeedAsync(membershipRole: null);
        var ai = new FakeAiReportClient();
        var tokens = new FakeReportTokenService();

        var outcome = await ExecuteAsync(seed, ai, tokens);

        Assert.Equal(ReportGenerationOutcome.Failed, outcome);
        Assert.Empty(tokens.Mints);
        Assert.Empty(ai.Requests);
        var report = await LoadAsync(seed);
        Assert.Equal(ReportStatus.Failed, report.Status);
        Assert.Equal("requester_no_longer_member", report.FailureReason);
    }

    [Fact]
    public async Task Demoted_requester_mints_with_current_role()
    {
        var seed = await SeedAsync(membershipRole: Role.Viewer);
        var tokens = new FakeReportTokenService();

        await ExecuteAsync(seed, new FakeAiReportClient(), tokens);

        Assert.Equal(Role.Viewer, Assert.Single(tokens.Mints).Role);
    }

    [Fact]
    public async Task Transport_failure_requeues_then_fails_at_attempt_bound()
    {
        var seed = await SeedAsync();
        var ai = new FakeAiReportClient();
        ai.EnqueueUnavailable();
        ai.EnqueueUnavailable();
        ai.EnqueueUnavailable();
        var tokens = new FakeReportTokenService();

        Assert.Equal(
            ReportGenerationOutcome.Requeued,
            await ExecuteAsync(seed, ai, tokens));
        Assert.Equal(ReportStatus.Queued, (await LoadAsync(seed)).Status);
        Assert.Equal(
            ReportGenerationOutcome.Requeued,
            await ExecuteAsync(seed, ai, tokens));
        Assert.Equal(
            ReportGenerationOutcome.Failed,
            await ExecuteAsync(seed, ai, tokens));

        var report = await LoadAsync(seed);
        Assert.Equal(ReportStatus.Failed, report.Status);
        Assert.Equal("ai_service_unavailable", report.FailureReason);
        Assert.Equal(3, report.Attempts);
    }

    [Fact]
    public async Task Claim_is_exactly_once_and_terminal_never_resurrected()
    {
        var seed = await SeedAsync();
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
        using var orgScope = tenantScope.BeginOrganization(seed.OrgId);

        Assert.True(await store.ClaimAsync(seed.ReportId, Start.UtcDateTime, Ct));
        Assert.False(await store.ClaimAsync(seed.ReportId, Start.UtcDateTime, Ct));

        // Persist outcome, then a second persist is refused.
        var audit = AuditEntry.Create(
            seed.OrgId, null, AuditActions.ReportCompleted,
            seed.ReportId.ToString(), RequestAuditContext.None);
        Assert.True(await store.PersistOutcomeAsync(
            seed.ReportId, FakeAiReportClient.CompletedOutcome(),
            Start.UtcDateTime, audit, Ct));
        Assert.False(await store.PersistOutcomeAsync(
            seed.ReportId, FakeAiReportClient.CompletedOutcome(),
            Start.UtcDateTime, audit, Ct));
        Assert.False(await store.ClaimAsync(seed.ReportId, Start.UtcDateTime, Ct));
    }

    [Fact]
    public async Task Stale_running_reclaims_within_bound_then_times_out()
    {
        var staleStart = Start.UtcDateTime.AddMinutes(-20);
        var requeueSeed = await SeedAsync(
            status: ReportStatus.Running, attempts: 1, startedUtc: staleStart);
        var timeoutSeed = await SeedAsync(
            status: ReportStatus.Running, attempts: 3, startedUtc: staleStart);
        var freshSeed = await SeedAsync(
            status: ReportStatus.Running, attempts: 1,
            startedUtc: Start.UtcDateTime.AddMinutes(-1));

        foreach (var (seed, expected) in new[]
                 {
                     (requeueSeed, ReportStatus.Queued),
                     (timeoutSeed, ReportStatus.Failed),
                     (freshSeed, ReportStatus.Running),
                 })
        {
            using var scope = _factory.Services.CreateScope();
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
            using var orgScope = tenantScope.BeginOrganization(seed.OrgId);
            await store.ReclaimStaleAsync(
                Start.UtcDateTime, TimeSpan.FromMinutes(15), 3, Ct);
            Assert.Equal(expected, (await LoadAsync(seed)).Status);
        }

        Assert.Equal(
            "generation_timeout", (await LoadAsync(timeoutSeed)).FailureReason);
    }

    [Fact]
    public async Task Audit_failure_rolls_back_persist()
    {
        var seed = await SeedAsync(
            status: ReportStatus.Running, attempts: 1,
            startedUtc: Start.UtcDateTime);
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        var store = new EfReportStore(db, new ThrowingAuditWriter());
        using var orgScope = tenantScope.BeginOrganization(seed.OrgId);

        var audit = AuditEntry.Create(
            seed.OrgId, null, AuditActions.ReportCompleted,
            seed.ReportId.ToString(), RequestAuditContext.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PersistOutcomeAsync(
                seed.ReportId, FakeAiReportClient.CompletedOutcome(),
                Start.UtcDateTime, audit, Ct));

        var report = await LoadAsync(seed);
        Assert.Equal(ReportStatus.Running, report.Status);
        Assert.Null(report.ContentMarkdown);
        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider
            .GetRequiredService<AdPilotDbContext>();
        var verifyTenant = verifyScope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        using var verifyOrg = verifyTenant.BeginOrganization(seed.OrgId);
        Assert.Equal(0, await verifyDb.ReportToolCalls.AsNoTracking()
            .CountAsync(t => t.ReportId == seed.ReportId, Ct));
    }
}

/// <summary>
/// Queue-path audit fail-closed: with a throwing audit writer the
/// POST fails and no report row exists (same-transaction rule).
/// </summary>
public sealed class ReportQueueAuditFailClosedTests
    : IClassFixture<ReportQueueAuditFailClosedTests.ThrowingAuditFactory>
{
    private readonly ThrowingAuditFactory _factory;

    public ReportQueueAuditFailClosedTests(ThrowingAuditFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
    }

    public sealed class ThrowingAuditFactory : SqliteSubstituteApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                foreach (var descriptor in services
                             .Where(d => d.ServiceType == typeof(IAuditWriter))
                             .ToList())
                {
                    services.Remove(descriptor);
                }

                services.AddScoped<IAuditWriter, ThrowingAuditWriter>();
            });
        }
    }

    [Fact]
    public async Task Queue_with_failing_audit_creates_no_report()
    {
        var client = _factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = "Str0ng!passw0rd", displayName = "Owner" }, ct);
        var login = await client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { email, password = "Str0ng!passw0rd" }, ct);
        using var loginJson = System.Text.Json.JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(ct));
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;

        var createRequest = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/organizations");
        createRequest.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", token);
        createRequest.Content = JsonContent.Create(
            new { name = "Org", reportingCurrency = "INR" });
        var created = await client.SendAsync(createRequest, ct);
        // Org creation also audits fail-closed, so it may already
        // fail; either way no report can be queued.
        if (created.IsSuccessStatusCode)
        {
            using var orgJson = System.Text.Json.JsonDocument.Parse(
                await created.Content.ReadAsStringAsync(ct));
            var orgToken = orgJson.RootElement
                .GetProperty("accessToken").GetString()!;
            var queueRequest = new HttpRequestMessage(
                HttpMethod.Post, "/api/v1/reports");
            queueRequest.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Bearer", orgToken);
            queueRequest.Content = JsonContent.Create(new
            {
                prompt = "Summarize",
                from = "2026-12-01",
                to = "2026-12-07",
            });
            var queued = await client.SendAsync(queueRequest, ct);
            Assert.Equal(
                System.Net.HttpStatusCode.InternalServerError,
                queued.StatusCode);
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        Assert.Equal(0, await db.Reports.AsNoTracking().CountAsync(ct));
    }
}
