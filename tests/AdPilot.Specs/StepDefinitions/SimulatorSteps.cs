using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Application.Simulations;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Specs.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T16 US-8 scenarios over HTTP with seeded generator history and a
/// fake ai-service math client (design §10 honesty split): optimal
/// split, rejected-scenario retention, Viewer save gate, tenant-field
/// rejection locally; RLS/Redis/compose chain in CI.
/// </summary>
[Binding]
public sealed class SimulatorSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SimulatorFactory _factory = new();
    private readonly HttpClient _client;
    private string _ownerToken = string.Empty;
    private Guid _orgId;
    private string _baselineTotal = string.Empty;
    private JsonDocument? _projection;
    private Guid _scenarioId;

    public SimulatorSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _projection?.Dispose();
        _factory.Dispose();
    }

    private sealed class StubHistory : ISimulationHistoryStore
    {
        public Task<SimulationHistory> GetHistoryAsync(
            DateRange range, CancellationToken ct)
        {
            var channels = new[]
            {
                (Channel.Google, "seed-org-a-google"),
                (Channel.Meta, "seed-org-a-meta"),
            }.Select(pair => new ChannelHistory(
                pair.Item1,
                DeterministicGenerator.Generate(pair.Item1, pair.Item2, range.To)
                    .Where(day => day.Date >= range.From && day.Date <= range.To)
                    .GroupBy(day => day.Date)
                    .OrderBy(group => group.Key)
                    .Select(group => new SimulationDailyRow(
                        group.Key,
                        group.Sum(day => day.Spend),
                        group.Sum(day => day.ConversionValue),
                        group.Sum(day => day.Conversions)))
                    .ToList())).ToList();
            return Task.FromResult(new SimulationHistory(channels));
        }
    }

    private sealed class StubAi : IAiSimulationClient
    {
        public Task<IReadOnlyList<FittedChannel>> FitAsync(
            IReadOnlyList<FitChannelInput> channels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FittedChannel>>(channels.Select(c =>
            {
                var spend = c.Rows.Sum(r => r.Spend);
                var revenue = c.Rows.Sum(r => r.Revenue);
                var conversions = c.Rows.Sum(r => r.Conversions);
                CurveModelDto Model(decimal ratio) => new(
                    "power",
                    ratio.ToString(CultureInfo.InvariantCulture),
                    "1", "0.9900", 30, 0, "0.020000", "medium");
                return new FittedChannel(
                    c.Channel,
                    Model(revenue / spend),
                    Model(conversions / spend),
                    "medium",
                    ["saturation_not_observed"]);
            }).ToList());

        public Task<AiProjectResult> ProjectAsync(
            string mode, decimal totalDailyBudget,
            IReadOnlyList<ProjectChannelInput> channels, CancellationToken ct)
        {
            var allocations = channels
                .Select(c => c.RecommendedMinDailySpend).ToList();
            var remaining = totalDailyBudget - allocations.Sum();
            foreach (var (channel, index) in channels
                         .Select((c, i) => (c, i))
                         .OrderByDescending(pair => decimal.Parse(
                             pair.c.RevenueModel.A,
                             CultureInfo.InvariantCulture)))
            {
                var add = Math.Min(
                    channel.RecommendedMaxDailySpend - allocations[index],
                    remaining);
                allocations[index] += add;
                remaining -= add;
            }

            var results = channels.Select((channel, index) =>
            {
                var warnings = new List<string>(channel.Warnings);
                var reasons = new List<string>();
                if (allocations[index]
                    <= channel.RecommendedMinDailySpend + 0.005m)
                {
                    warnings.Add("at_recommended_min");
                    reasons.Add("at_recommended_min");
                }

                return new ProjectChannelDto(
                    channel.Channel,
                    Money(allocations[index]),
                    Money(decimal.Parse(
                        channel.RevenueModel.A,
                        CultureInfo.InvariantCulture) * allocations[index]),
                    "10",
                    channel.RevenueModel.A,
                    channel.Confidence,
                    reasons,
                    warnings);
            }).ToList();
            var revenue = results.Sum(
                r => decimal.Parse(r.ProjectedRevenue,
                    CultureInfo.InvariantCulture));
            var modelBaselineRevenue = channels.Sum(c =>
                decimal.Parse(
                    c.RevenueModel.A, CultureInfo.InvariantCulture)
                * c.CurrentDailySpend);
            var currentTotal = channels.Sum(c => c.CurrentDailySpend);
            return Task.FromResult(new AiProjectResult(
                results,
                Money(currentTotal),
                Money(modelBaselineRevenue),
                "20",
                MetricCalculator.FormatRatio(
                    modelBaselineRevenue / currentTotal),
                Money(revenue),
                "20",
                MetricCalculator.FormatRatio(revenue / totalDailyBudget),
                Money(revenue * 0.95m),
                Money(revenue * 1.05m),
                ["saturation_not_observed"]));
        }

        private static string Money(decimal value) =>
            MetricCalculator.FormatMoney(value);
    }

    private sealed class StubCache : ISimulationCache
    {
        private readonly Dictionary<string, string> _entries = [];

        public Task<AnalyticsCacheEntry> GetAsync(
            Guid organizationId, int days, string canonical,
            CancellationToken ct)
        {
            var key = SimulationCacheKey.Build(organizationId, 0, days, canonical);
            return Task.FromResult(new AnalyticsCacheEntry(
                _entries.TryGetValue(key, out var value) ? value : null, 0));
        }

        public Task SetAsync(
            Guid organizationId, long generation, int days, string canonical,
            string value, CancellationToken ct)
        {
            _entries[SimulationCacheKey.Build(
                organizationId, generation, days, canonical)] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class SimulatorFactory : SqliteSubstituteApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISimulationHistoryStore>();
                services.AddSingleton<ISimulationHistoryStore, StubHistory>();
                services.RemoveAll<IAiSimulationClient>();
                services.AddSingleton<IAiSimulationClient, StubAi>();
                services.RemoveAll<ISimulationCache>();
                services.AddSingleton<ISimulationCache, StubCache>();
            });
        }
    }

    [Given("an organization owner for the simulator")]
    public async Task GivenOwner()
    {
        (_ownerToken, _orgId) = await CreateOwnerAsync();
        var baseline = await SendAsync(
            HttpMethod.Get, "/api/v1/simulations/baseline?days=30", _ownerToken);
        AssertStatus(baseline, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await baseline.Content.ReadAsStringAsync());
        _baselineTotal = json.RootElement
            .GetProperty("totalDailyBudget").GetString()!;
    }

    [When("the owner applies the optimal split at the baseline total")]
    public async Task WhenOptimize()
    {
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", _ownerToken,
            new
            {
                windowDays = 30,
                totalDailyBudget = _baselineTotal,
                mode = "optimize",
            });
        AssertStatus(response, HttpStatusCode.OK);
        _projection = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
    }

    [Then("allocations sum to the total exactly with reasons and warnings")]
    public void ThenOptimal()
    {
        var channels = _projection!.RootElement.GetProperty("channels")
            .EnumerateArray().ToList();
        var sum = channels.Sum(c => decimal.Parse(
            c.GetProperty("dailySpend").GetString()!,
            CultureInfo.InvariantCulture));
        AssertEqual(
            decimal.Parse(_baselineTotal, CultureInfo.InvariantCulture), sum);
        AssertTrue(channels.Any(c => c.GetProperty("reasons")
            .EnumerateArray().Any()));
        AssertTrue(_projection.RootElement.GetProperty("warnings")
            .EnumerateArray().Any());
    }

    [When("the owner saves and rejects a scenario")]
    public async Task WhenSaveReject()
    {
        var saved = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/scenarios", _ownerToken,
            new
            {
                name = "US-8 scenario",
                windowDays = 30,
                totalDailyBudget = _baselineTotal,
                mode = "optimize",
            });
        AssertStatus(saved, HttpStatusCode.Created);
        using var json = JsonDocument.Parse(
            await saved.Content.ReadAsStringAsync());
        _scenarioId = Guid.Parse(json.RootElement.GetProperty("id").GetString()!);
        var rejected = await SendAsync(
            HttpMethod.Post,
            $"/api/v1/simulations/scenarios/{_scenarioId}/reject", _ownerToken);
        AssertStatus(rejected, HttpStatusCode.OK);
    }

    [Then("it shows Rejected with decider and nothing was applied")]
    public async Task ThenRejected()
    {
        var response = await SendAsync(
            HttpMethod.Get,
            $"/api/v1/simulations/scenarios/{_scenarioId}", _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        AssertEqual("Rejected", json.RootElement
            .GetProperty("status").GetString());
        AssertTrue(json.RootElement.GetProperty("decidedBy").GetString()
            is not null);
    }

    [Then("a viewer in the organization cannot save a scenario")]
    public async Task ThenViewerCannotSave()
    {
        var viewer = await MemberTokenAsync(Role.Viewer);
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/scenarios", viewer,
            new
            {
                name = "Viewer attempt",
                windowDays = 30,
                totalDailyBudget = _baselineTotal,
                mode = "optimize",
            });
        AssertStatus(response, HttpStatusCode.Forbidden);
    }

    [Then("a projection naming another organization is rejected")]
    public async Task ThenTenantFieldRejected()
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/simulations/project")
        {
            Content = new StringContent(
                "{\"windowDays\":30,\"totalDailyBudget\":\""
                + _baselineTotal
                + "\",\"mode\":\"optimize\",\"organizationId\":\""
                + Guid.NewGuid() + "\"}",
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _ownerToken);
        var response = await _client.SendAsync(request);
        AssertStatus(response, HttpStatusCode.BadRequest);
    }

    private async Task<(string Token, Guid OrganizationId)> CreateOwnerAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Owner" });
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password });
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;
        var created = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations", token,
            new { name = $"Org {Guid.NewGuid():N}", reportingCurrency = "INR" });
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

    private static void AssertStatus(
        HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            throw new InvalidOperationException(
                $"Expected {expected}, got {response.StatusCode}.");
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

    private static void AssertTrue(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Expected true.");
        }
    }
}
