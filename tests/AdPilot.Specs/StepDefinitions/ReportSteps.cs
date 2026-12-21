using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Mcp;
using AdPilot.Application.Reports;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Specs.Support;
using Microsoft.Extensions.DependencyInjection;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T14 US-7 scenarios over HTTP + direct worker-tick execution with
/// a fake ai-service client (design §9 honesty split): queue,
/// claim/mint/generate/persist and read paths locally; RLS and the
/// real compose chain in CI.
/// </summary>
[Binding]
public sealed class ReportSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory = new();
    private readonly HttpClient _client;
    private readonly FakeAiClient _ai = new();
    private string _ownerToken = string.Empty;
    private Guid _orgId;
    private Guid _reportId;

    public ReportSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    private sealed class FakeAiClient : IAiReportClient
    {
        public AiGenerateOutcome Next { get; set; } = Completed();

        public Task<AiGenerateOutcome> GenerateAsync(
            AiGenerateRequest request, CancellationToken ct) =>
            Task.FromResult(Next);

        public static AiGenerateOutcome Completed() => new(
            Completed: true,
            ContentMarkdown: "## Summary\nSpend was 1234.5000 INR [tc:1].",
            CitationsJson:
                "[{\"toolCallId\":\"1\",\"toolName\":\"get_performance_summary\"}]",
            ToolCalls:
            [
                new AiToolCallLog(
                    1, "get_performance_summary",
                    "{\"from\":\"2026-12-01\",\"to\":\"2026-12-07\"}",
                    1, 42, "success"),
            ],
            ModelName: "fake-llm",
            PromptVersion: "report-v1",
            FailureReason: null,
            ViolationsJson: null);

        public static AiGenerateOutcome Invented() => new(
            Completed: false,
            ContentMarkdown: null,
            CitationsJson: null,
            ToolCalls: Completed().ToolCalls,
            ModelName: "fake-llm",
            PromptVersion: "report-v1",
            FailureReason: "numeric validation failed after one repair",
            ViolationsJson: "[{\"figure\":\"9999\",\"reason\":\"no citation\"}]");
    }

    private sealed class FakeTokens : IReportTokenService
    {
        public string Mint(
            Guid userId, Guid organizationId, Role role, Guid reportId) =>
            "fake-report-token";

        public Task<ReportTokenClaims?> ValidateAsync(
            string token, CancellationToken ct) =>
            Task.FromResult<ReportTokenClaims?>(null);
    }

    [Given("an organization owner for reports")]
    public async Task GivenOwner()
    {
        (_ownerToken, _orgId) = await CreateOwnerAsync();
    }

    [Given("the ai-service will reject the draft as invented")]
    public void GivenInvented() => _ai.Next = FakeAiClient.Invented();

    [When("the owner queues a report for 2026-12-01 to 2026-12-07")]
    public async Task WhenQueue()
    {
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", _ownerToken,
            new
            {
                prompt = "Summarize last week",
                from = "2026-12-01",
                to = "2026-12-07",
            });
        AssertStatus(response, HttpStatusCode.Accepted);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        _reportId = Guid.Parse(json.RootElement.GetProperty("id").GetString()!);
    }

    [When("the generation worker tick runs")]
    public async Task WhenWorkerTick()
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
        var generator = new ReportGenerator(
            store, new FakeTokens(), _ai, new ReportOptions(),
            TimeProvider.System);
        using var orgScope = tenantScope.BeginOrganization(_orgId);
        await generator.ExecuteAsync(_orgId, _reportId, CancellationToken.None);
    }

    [Then("the report is Completed with citations and a tool-call log")]
    public async Task ThenCompleted()
    {
        using var detail = await GetJsonAsync(
            $"/api/v1/reports/{_reportId}", _ownerToken);
        AssertEqual(
            "Completed",
            detail.RootElement.GetProperty("status").GetString());
        var content = detail.RootElement
            .GetProperty("contentMarkdown").GetString()!;
        if (!content.Contains("[tc:1]"))
        {
            throw new InvalidOperationException(
                $"Expected citation in content, got: {content}");
        }

        var citations = detail.RootElement.GetProperty("citations");
        AssertEqual(1, citations.GetArrayLength());
        AssertEqual(
            "get_performance_summary",
            citations[0].GetProperty("toolName").GetString());

        using var toolCalls = await GetJsonAsync(
            $"/api/v1/reports/{_reportId}/tool-calls", _ownerToken);
        AssertEqual(1, toolCalls.RootElement.GetArrayLength());
        AssertEqual(
            "1", toolCalls.RootElement[0].GetProperty("toolCallId").GetString());
    }

    [Then("the report is Failed with violations and no content")]
    public async Task ThenFailed()
    {
        using var detail = await GetJsonAsync(
            $"/api/v1/reports/{_reportId}", _ownerToken);
        AssertEqual(
            "Failed", detail.RootElement.GetProperty("status").GetString());
        AssertEqual(
            JsonValueKind.Null,
            detail.RootElement.GetProperty("contentMarkdown").ValueKind);
        AssertEqual(
            1, detail.RootElement.GetProperty("violations").GetArrayLength());
    }

    [Then("a different organization gets 404 for the report")]
    public async Task ThenCrossTenant()
    {
        var (otherToken, _) = await CreateOwnerAsync();
        var response = await SendAsync(
            HttpMethod.Get, $"/api/v1/reports/{_reportId}", otherToken);
        AssertStatus(response, HttpStatusCode.NotFound);
    }

    [Then("a viewer in the organization cannot queue a report")]
    public async Task ThenViewerCannotGenerate()
    {
        var viewerToken = await MemberTokenAsync(Role.Viewer);
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/reports", viewerToken,
            new
            {
                prompt = "Summarize",
                from = "2026-12-01",
                to = "2026-12-07",
            });
        AssertStatus(response, HttpStatusCode.Forbidden);
    }

    private async Task<(string Token, Guid OrgId)> CreateOwnerAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Spec Owner" });
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password });
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;
        var created = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations", token,
            new { name = $"Spec Org {Guid.NewGuid():N}", reportingCurrency = "INR" });
        AssertStatus(created, HttpStatusCode.Created);
        using var orgJson = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync());
        return (
            orgJson.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(orgJson.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
    }

    private async Task<string> MemberTokenAsync(Role role)
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var register = await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Member" });
        using var registerJson = JsonDocument.Parse(
            await register.Content.ReadAsStringAsync());
        var userId = Guid.Parse(registerJson.RootElement
            .GetProperty("user").GetProperty("id").GetString()!);
        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(_orgId);
            db.Memberships.Add(new Membership
            {
                UserId = userId, OrganizationId = _orgId, Role = role,
            });
            await db.SaveChangesAsync();
        }

        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password });
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        return loginJson.RootElement.GetProperty("accessToken").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await _client.SendAsync(request);
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string token)
    {
        var response = await SendAsync(HttpMethod.Get, url, token);
        AssertStatus(response, HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static void AssertStatus(
        HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            throw new InvalidOperationException(
                $"Expected {(int)expected}, got {(int)response.StatusCode}.");
        }
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException(
                $"Expected {expected}, got {actual}.");
        }
    }
}
