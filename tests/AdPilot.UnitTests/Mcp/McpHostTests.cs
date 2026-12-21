extern alias McpHost;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Application.Anomalies;
using AdPilot.Application.Mcp;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Mcp;
using AdPilot.UnitTests.Analytics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Mcp;

/// <summary>
/// T12 host tests: stateless Streamable HTTP through the real SDK
/// transport with fake stores (SQLite/fake honesty rule — RLS proof
/// is CI Testcontainers + compose smoke). Verifies per-request
/// tool-list filtering, unknown-argument rejection reaching our
/// dispatcher (not SDK leniency), and 401 fail-closed auth.
/// </summary>
public sealed class McpHostTests : IClassFixture<McpHostTests.McpFactory>
{
    private readonly McpFactory _factory;

    public McpHostTests(McpFactory factory) => _factory = factory;

    public sealed class McpFactory : WebApplicationFactory<McpHost::Program>
    {
        public const string SigningKey =
            "test-only-mcp-host-signing-key-0123456789abcdef";

        public McpFactory()
        {
            // AddAdPilotMcp binds eagerly at startup (fail-fast), so
            // the key must be in the environment before Program runs;
            // ConfigureAppConfiguration applies too late for eager
            // reads. Fixed test-only value, process-wide is fine.
            Environment.SetEnvironmentVariable("Mcp__SigningKey", SigningKey);
        }

        public RecordingAuditWriter Audit { get; } = new();
        public TenantFakeAnalyticsStore AnalyticsStore { get; private set; } =
            null!;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Mcp:SigningKey"] = SigningKey,
                });
            });
            builder.ConfigureServices(services =>
            {
                Replace<IAnalyticsCache>(
                    services,
                    _ => new FakeAnalyticsCache(TimeProvider.System));
                Replace<IAnalyticsStore>(services, sp =>
                {
                    var store = new TenantFakeAnalyticsStore(
                        sp.GetRequiredService<ITenantContext>());
                    store.TotalsByOrg[McpHarness.OrgA] = new AdditiveTotals(
                        1000m, 10000, 500, 50m, 2500m);
                    AnalyticsStore = store;
                    return store;
                });
                Replace<IAnomalyStore>(services, _ => new FakeAnomalyStore());
                Replace<IRecommendationStore>(
                    services, _ => new FakeRecommendationStore());
                Replace<IAuditWriter>(services, _ => Audit);
            });
        }

        private static void Replace<TService>(
            IServiceCollection services,
            Func<IServiceProvider, TService> factory)
            where TService : class
        {
            foreach (var descriptor in services
                         .Where(d => d.ServiceType == typeof(TService))
                         .ToList())
            {
                services.Remove(descriptor);
            }

            services.AddScoped<TService>(factory);
        }
    }

    private static string Mint(Role role, string audience = "mcp")
    {
        if (audience == "mcp")
        {
            return new ReportTokenService(
                new McpOptions { SigningKey = McpFactory.SigningKey },
                TimeProvider.System).Mint(
                McpHarness.UserId, McpHarness.OrgA, role,
                Guid.NewGuid());
        }

        // User-token audience with the same key (SEC-6 shape).
        var now = DateTime.UtcNow;
        var descriptor = new Microsoft.IdentityModel.Tokens
            .SecurityTokenDescriptor
        {
            Issuer = "adpilot",
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(10),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = McpHarness.UserId.ToString(),
                ["org_id"] = McpHarness.OrgA.ToString(),
                ["role"] = role.ToString(),
                ["report_id"] = Guid.NewGuid().ToString(),
                ["scope"] = "read",
            },
            SigningCredentials = new Microsoft.IdentityModel.Tokens
                .SigningCredentials(
                    new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(
                        Encoding.UTF8.GetBytes(McpFactory.SigningKey)),
                    Microsoft.IdentityModel.Tokens
                        .SecurityAlgorithms.HmacSha256),
        };
        return new Microsoft.IdentityModel.JsonWebTokens
            .JsonWebTokenHandler().CreateToken(descriptor);
    }

    private async Task<(HttpStatusCode Status, JsonDocument? Body)> RpcAsync(
        string? token, string method, string paramsJson)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        if (token is not null)
        {
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
        }

        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        request.Content = new StringContent(
            $$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{paramsJson}}}""",
            Encoding.UTF8,
            "application/json");
        using var response = await client.SendAsync(
            request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);
        return (response.StatusCode, ParseRpcBody(text));
    }

    /// <summary>Streamable HTTP may answer JSON or SSE-framed data lines.</summary>
    private static JsonDocument? ParseRpcBody(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var json = text.TrimStart().StartsWith('{')
            ? text
            : string.Join(
                "\n",
                text.Split('\n')
                    .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                    .Select(line => line["data:".Length..].Trim()));
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonDocument.Parse(json);
    }

    [Fact]
    public async Task NoToken_Unauthorized()
    {
        var (status, _) = await RpcAsync(null, "tools/list", "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Sec6_UserAudienceToken_Unauthorized()
    {
        var (status, _) = await RpcAsync(
            Mint(Role.Owner, audience: "adpilot-api"), "tools/list", "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task OwnerListsFourTools_ViewerListsThree()
    {
        var (ownerStatus, ownerBody) = await RpcAsync(
            Mint(Role.Owner), "tools/list", "{}");
        Assert.Equal(HttpStatusCode.OK, ownerStatus);
        var ownerTools = ToolNames(ownerBody!);
        Assert.Equal(4, ownerTools.Count);
        Assert.Contains(McpToolCatalog.BudgetRecommendations, ownerTools);

        var (viewerStatus, viewerBody) = await RpcAsync(
            Mint(Role.Viewer), "tools/list", "{}");
        Assert.Equal(HttpStatusCode.OK, viewerStatus);
        var viewerTools = ToolNames(viewerBody!);
        Assert.Equal(3, viewerTools.Count);
        Assert.DoesNotContain(
            McpToolCatalog.BudgetRecommendations, viewerTools);
    }

    [Fact]
    public async Task SummaryCall_ReturnsEnvelopeWithSpend()
    {
        var (status, body) = await RpcAsync(
            Mint(Role.Owner),
            "tools/call",
            """
            {"name":"get_performance_summary","arguments":
              {"dateFrom":"2026-12-01","dateTo":"2026-12-07"}}
            """);
        Assert.Equal(HttpStatusCode.OK, status);
        var result = body!.RootElement.GetProperty("result");
        Assert.False(
            result.TryGetProperty("isError", out var isError)
            && isError.GetBoolean());
        var structured = result.GetProperty("structuredContent");
        Assert.Equal(
            "1000.00",
            structured.GetProperty("data").GetProperty("totals")
                .GetProperty("spend").GetProperty("value").GetString());
    }

    [Fact]
    public async Task Sec1_ExtraArgument_RejectedThroughTransport()
    {
        var (status, body) = await RpcAsync(
            Mint(Role.Owner),
            "tools/call",
            """
            {"name":"get_performance_summary","arguments":
              {"dateFrom":"2026-12-01","dateTo":"2026-12-07",
               "organizationId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}}
            """);
        Assert.Equal(HttpStatusCode.OK, status);
        var result = body!.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains(
            McpErrorCodes.InvalidArguments,
            result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Sec4_ViewerDirectCall_DeniedThroughTransport()
    {
        var (status, body) = await RpcAsync(
            Mint(Role.Viewer),
            "tools/call",
            """{"name":"get_budget_recommendations","arguments":{}}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var result = body!.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains(
            McpErrorCodes.PermissionDenied,
            result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static List<string> ToolNames(JsonDocument body) =>
        body.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!)
            .ToList();
}
