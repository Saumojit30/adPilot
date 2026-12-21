using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Reports;

/// <summary>
/// T14 reports API over HTTP (FR-6.3–6.5, design §2/§5): Analyst
/// queues (202), Viewer reads but cannot generate or see the
/// tool-call log, validation, status filter, export rules,
/// cross-tenant identical 404, no-org 403, audit requested row
/// without prompt text. SQLite substitute: endpoint logic only,
/// never RLS (CI proves).
/// </summary>
public sealed class ReportsApiTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public ReportsApiTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Session(string AccessToken, Guid OrganizationId);

    private async Task<Session> OwnerAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Owner" }, Ct);
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;
        var created = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations", token,
            new { name = $"Org {Guid.NewGuid():N}", reportingCurrency = "INR" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var orgJson = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync(Ct));
        return new Session(
            orgJson.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(orgJson.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
    }

    private async Task<string> MemberTokenAsync(Guid organizationId, Role role)
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var register = await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Member" }, Ct);
        using var registerJson = JsonDocument.Parse(
            await register.Content.ReadAsStringAsync(Ct));
        var userId = Guid.Parse(registerJson.RootElement
            .GetProperty("user").GetProperty("id").GetString()!);
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(organizationId);
            db.Memberships.Add(new Membership
            {
                UserId = userId, OrganizationId = organizationId, Role = role,
            });
            await db.SaveChangesAsync(Ct);
        }

        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        return loginJson.RootElement.GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null)
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await _client.SendAsync(request, Ct);
    }

    private async Task<Guid> QueueReportAsync(string token)
    {
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", token,
            new
            {
                prompt = "Summarize last week",
                from = "2026-12-01",
                to = "2026-12-07",
            });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Queued", json.RootElement.GetProperty("status").GetString());
        return Guid.Parse(json.RootElement.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task Analyst_queues_viewer_reads_but_cannot_generate()
    {
        var owner = await OwnerAsync();
        var analyst = await MemberTokenAsync(owner.OrganizationId, Role.Analyst);
        var viewer = await MemberTokenAsync(owner.OrganizationId, Role.Viewer);

        var viewerPost = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", viewer,
            new { prompt = "x", from = "2026-12-01", to = "2026-12-07" });
        Assert.Equal(HttpStatusCode.Forbidden, viewerPost.StatusCode);

        var reportId = await QueueReportAsync(analyst);

        var list = await SendAsync(HttpMethod.Get, "/api/v1/reports", viewer);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var listJson = JsonDocument.Parse(
            await list.Content.ReadAsStringAsync(Ct));
        var item = Assert.Single(
            listJson.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal(reportId.ToString(), item.GetProperty("id").GetString());
        Assert.Equal("Queued", item.GetProperty("status").GetString());
        Assert.False(item.TryGetProperty("contentMarkdown", out _));

        var detail = await SendAsync(
            HttpMethod.Get, $"/api/v1/reports/{reportId}", viewer);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var detailJson = JsonDocument.Parse(
            await detail.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Queued", detailJson.RootElement.GetProperty("status").GetString());
        Assert.Equal(
            JsonValueKind.Null,
            detailJson.RootElement.GetProperty("contentMarkdown").ValueKind);

        // Tool-call log is Analyst+ (contract); Viewer is 403.
        var viewerToolCalls = await SendAsync(
            HttpMethod.Get, $"/api/v1/reports/{reportId}/tool-calls", viewer);
        Assert.Equal(HttpStatusCode.Forbidden, viewerToolCalls.StatusCode);
        var analystToolCalls = await SendAsync(
            HttpMethod.Get, $"/api/v1/reports/{reportId}/tool-calls", analyst);
        Assert.Equal(HttpStatusCode.OK, analystToolCalls.StatusCode);

        // Audit: report.requested with prompt length, never prompt text.
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
        var audit = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditActions.ReportRequested
                        && a.Target == reportId.ToString())
            .SingleAsync(Ct);
        Assert.DoesNotContain("Summarize", audit.DetailJson ?? string.Empty);
        Assert.Contains("promptLength", audit.DetailJson ?? string.Empty);
    }

    [Fact]
    public async Task Validation_status_filter_and_export_rules()
    {
        var owner = await OwnerAsync();

        var badPrompt = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", owner.AccessToken,
            new { prompt = "  ", from = "2026-12-01", to = "2026-12-07" });
        Assert.Equal(HttpStatusCode.BadRequest, badPrompt.StatusCode);

        var badRange = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", owner.AccessToken,
            new { prompt = "x", from = "2026-12-07", to = "2026-12-01" });
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);

        var longRange = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", owner.AccessToken,
            new { prompt = "x", from = "2025-01-01", to = "2026-12-31" });
        Assert.Equal(HttpStatusCode.BadRequest, longRange.StatusCode);

        var badStatus = await SendAsync(
            HttpMethod.Get, "/api/v1/reports?status=Nope", owner.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);

        var reportId = await QueueReportAsync(owner.AccessToken);

        var filtered = await SendAsync(
            HttpMethod.Get, "/api/v1/reports?status=Completed", owner.AccessToken);
        using var filteredJson = JsonDocument.Parse(
            await filtered.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, filteredJson.RootElement.GetProperty("total").GetInt32());

        // Queued export is 409 report.not_completed; pdf is 400.
        var exportQueued = await SendAsync(
            HttpMethod.Get, $"/api/v1/reports/{reportId}/export", owner.AccessToken);
        Assert.Equal(HttpStatusCode.Conflict, exportQueued.StatusCode);
        using var exportJson = JsonDocument.Parse(
            await exportQueued.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "report.not_completed",
            exportJson.RootElement.GetProperty("code").GetString());

        var exportPdf = await SendAsync(
            HttpMethod.Get,
            $"/api/v1/reports/{reportId}/export?format=pdf", owner.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, exportPdf.StatusCode);
    }

    [Fact]
    public async Task Completed_export_is_verbatim_markdown_with_citations()
    {
        var owner = await OwnerAsync();
        var reportId = await QueueReportAsync(owner.AccessToken);

        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
            var report = await db.Reports.SingleAsync(r => r.Id == reportId, Ct);
            report.Status = ReportStatus.Completed;
            report.ContentMarkdown = "## Summary\nSpend 1234.5000 [tc:1].";
            report.CitationsJson =
                "[{\"toolCallId\":\"1\",\"toolName\":\"get_performance_summary\"}]";
            report.CompletedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(Ct);
        }

        var export = await SendAsync(
            HttpMethod.Get,
            $"/api/v1/reports/{reportId}/export?format=md", owner.AccessToken);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal(
            "text/markdown", export.Content.Headers.ContentType?.MediaType);
        var body = await export.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Spend 1234.5000 [tc:1].", body);
        Assert.Contains("- [tc:1] get_performance_summary", body);
    }

    [Fact]
    public async Task Cross_tenant_identical_404_and_no_org_403()
    {
        var ownerA = await OwnerAsync();
        var ownerB = await OwnerAsync();
        var reportId = await QueueReportAsync(ownerA.AccessToken);

        foreach (var url in new[]
                 {
                     $"/api/v1/reports/{reportId}",
                     $"/api/v1/reports/{reportId}/tool-calls",
                     $"/api/v1/reports/{reportId}/export",
                     $"/api/v1/reports/{Guid.NewGuid()}",
                 })
        {
            var response = await SendAsync(
                HttpMethod.Get, url, ownerB.AccessToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(Ct));
            Assert.Equal(
                "resource.not_found",
                json.RootElement.GetProperty("code").GetString());
        }

        // No-org token -> 403 tenant.forbidden; anonymous -> 401.
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "NoOrg" }, Ct);
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        var noOrgToken = loginJson.RootElement
            .GetProperty("accessToken").GetString()!;
        var noOrg = await SendAsync(HttpMethod.Get, "/api/v1/reports", noOrgToken);
        Assert.Equal(HttpStatusCode.Forbidden, noOrg.StatusCode);
        using var noOrgJson = JsonDocument.Parse(
            await noOrg.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "tenant.forbidden",
            noOrgJson.RootElement.GetProperty("code").GetString());

        var anonymous = await SendAsync(HttpMethod.Get, "/api/v1/reports", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }
}
