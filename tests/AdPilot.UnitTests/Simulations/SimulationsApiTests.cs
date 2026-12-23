using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AdPilot.Application.Simulations;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Simulations;

/// <summary>
/// T16 simulator API over HTTP (FR-7.2/7.3, US-8, design §5/§10):
/// seeded Org A baseline/optimize acceptance, validation matrix
/// (float money, unknown tenant field, sum mismatch, hard max),
/// Viewer read vs Analyst save, scenario lifecycle + audit,
/// cross-tenant identical 404, no-org 403, cache generation
/// invalidation, ai-service unavailable 503. SQLite substitute +
/// fake history/ai/cache: endpoint logic only, never RLS (CI proves).
///
/// Deviation recorded in design §13: the pinned optimize direction
/// (Google→Meta, Meta at recommended max) is contradicted by the
/// deterministic generator's actual marginals (Google ≈3.024 >
/// Meta ≈3.008 after clamp), so the honest optimum shifts
/// Meta→Google with Meta at its recommended min. Asserted as such.
/// </summary>
public sealed class SimulationsApiTests
    : IClassFixture<SimulationsApiTests.Factory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly Factory _factory;
    private readonly HttpClient _client;

    public SimulationsApiTests(Factory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _factory.Reset();
        _client = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Factory : SqliteSubstituteApiFactory
    {
        public FakeSimulationHistoryStore History { get; } = new();
        public FakeAiSimulationClient Ai { get; } = new();
        public FakeSimulationCache Cache { get; } = new();

        public void Reset()
        {
            History.UseSeededOrgA = true;
            History.Scripted.Clear();
            Ai.Unavailable = false;
            Ai.FitRevenueScale = 1m;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                Replace<ISimulationHistoryStore>(services, History);
                Replace<IAiSimulationClient>(services, Ai);
                Replace<ISimulationCache>(services, Cache);
            });
        }

        private static void Replace<T>(IServiceCollection services, T instance)
            where T : class
        {
            foreach (var descriptor in services
                         .Where(d => d.ServiceType == typeof(T)).ToList())
            {
                services.Remove(descriptor);
            }

            services.AddSingleton(instance);
        }
    }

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

    private async Task<HttpResponseMessage> SendRawAsync(
        string url, string token, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request, Ct);
    }

    private async Task<JsonDocument> BaselineAsync(string token)
    {
        var response = await SendAsync(
            HttpMethod.Get, "/api/v1/simulations/baseline?days=30", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    private static decimal Dec(JsonElement element, string property) =>
        decimal.Parse(
            element.GetProperty(property).GetString()!,
            CultureInfo.InvariantCulture);

    [Fact]
    public async Task Seeded_org_a_baseline_google_meta_only_medium_confidence()
    {
        var owner = await OwnerAsync();
        using var baseline = await BaselineAsync(owner.AccessToken);
        var root = baseline.RootElement;
        var channels = root.GetProperty("channels").EnumerateArray().ToList();
        Assert.Equal(
            ["google", "meta"],
            channels.Select(c => c.GetProperty("channel").GetString()));
        foreach (var channel in channels)
        {
            Assert.Equal(
                "medium", channel.GetProperty("confidence").GetString());
            Assert.Contains(
                "saturation_not_observed",
                channel.GetProperty("warnings").EnumerateArray()
                    .Select(w => w.GetString()));
            var current = Dec(channel, "currentDailySpend");
            Assert.Equal(
                Math.Round(current * 0.5m, 2, MidpointRounding.AwayFromZero),
                Dec(channel, "recommendedMinDailySpend"));
            Assert.Equal(
                Math.Round(current * 1.5m, 2, MidpointRounding.AwayFromZero),
                Dec(channel, "recommendedMaxDailySpend"));
            Assert.True(
                Dec(channel, "hardMaxDailySpend")
                >= Dec(channel, "recommendedMaxDailySpend"));
        }

        Assert.Equal("sim-v1", root.GetProperty("modelVersion").GetString());
    }

    [Fact]
    public async Task Seeded_optimize_shifts_toward_higher_marginal_exact_total()
    {
        var owner = await OwnerAsync();
        using var baseline = await BaselineAsync(owner.AccessToken);
        var total = baseline.RootElement
            .GetProperty("totalDailyBudget").GetString()!;
        var channels = baseline.RootElement.GetProperty("channels")
            .EnumerateArray().ToList();
        var google = channels[0];
        var meta = channels[1];

        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", owner.AccessToken,
            new { windowDays = 30, totalDailyBudget = total, mode = "optimize" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        var projected = json.RootElement.GetProperty("channels")
            .EnumerateArray().ToList();
        var googleSpend = Dec(projected[0], "dailySpend");
        var metaSpend = Dec(projected[1], "dailySpend");
        // Exact total to the cent.
        Assert.Equal(
            decimal.Parse(total, CultureInfo.InvariantCulture),
            googleSpend + metaSpend);
        // Honest optimum on generator data (design §13 deviation):
        // Google marginal > Meta, so budget shifts Meta→Google and
        // Meta lands at its recommended min within one cent.
        Assert.True(googleSpend > Dec(google, "currentDailySpend"));
        Assert.True(metaSpend < Dec(meta, "currentDailySpend"));
        Assert.True(
            Math.Abs(metaSpend - Dec(meta, "recommendedMinDailySpend")) <= 0.01m);
        Assert.True(
            googleSpend >= Dec(google, "recommendedMinDailySpend"));
        Assert.NotEmpty(json.RootElement.GetProperty("warnings")
            .EnumerateArray().ToList());
    }

    [Fact]
    public async Task Delta_is_model_vs_model_when_fit_sits_below_actuals()
    {
        // Regression (CI smoke delta -40.53): fitted curve 1% below
        // actuals made the optimal split look negative when delta
        // compared projected (model) to baseline (actual). Delta
        // must compare against the model at the current allocation.
        _factory.Ai.FitRevenueScale = 0.99m;
        var owner = await OwnerAsync();
        using var baseline = await BaselineAsync(owner.AccessToken);
        var total = baseline.RootElement
            .GetProperty("totalDailyBudget").GetString()!;

        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", owner.AccessToken,
            new { windowDays = 30, totalDailyBudget = total, mode = "optimize" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        var root = json.RootElement;
        var actualRevenue = Dec(root.GetProperty("baseline"), "dailyRevenue");
        var modelRevenue = Dec(
            root.GetProperty("modelBaseline"), "dailyRevenue");
        var projectedRevenue = Dec(
            root.GetProperty("projected"), "dailyRevenue");
        var delta = Dec(root.GetProperty("delta"), "dailyRevenue");

        // Fit error present: model and projection both below actuals…
        Assert.True(modelRevenue < actualRevenue);
        Assert.True(projectedRevenue < actualRevenue);
        // …yet the allocation gain is honestly positive.
        Assert.True(delta > 0);
        Assert.Equal(projectedRevenue - modelRevenue, delta);
        Assert.True(
            Dec(root.GetProperty("delta"), "dailyRevenuePct") > 0);
    }

    [Fact]
    public async Task Custom_extrapolation_warning_and_hard_max_rejected()
    {
        var owner = await OwnerAsync();
        using var baseline = await BaselineAsync(owner.AccessToken);
        var channels = baseline.RootElement.GetProperty("channels")
            .EnumerateArray().ToList();
        var metaHistMax = Dec(channels[1], "historicalMaxDailySpend");
        var metaHardMax = Dec(channels[1], "hardMaxDailySpend");
        var googleCurrent = Dec(channels[0], "currentDailySpend");

        var metaAlloc = Math.Min(metaHistMax * 2m + 100m, metaHardMax);
        var total = googleCurrent + metaAlloc;
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", owner.AccessToken,
            new
            {
                windowDays = 30,
                totalDailyBudget = total.ToString("F2", CultureInfo.InvariantCulture),
                mode = "custom",
                allocations = new[]
                {
                    new
                    {
                        channel = "google",
                        dailySpend = googleCurrent.ToString(
                            "F2", CultureInfo.InvariantCulture),
                    },
                    new
                    {
                        channel = "meta",
                        dailySpend = metaAlloc.ToString(
                            "F2", CultureInfo.InvariantCulture),
                    },
                },
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        var metaProjected = json.RootElement.GetProperty("channels")[1];
        Assert.Contains(
            "extrapolation_beyond_2x_historical_max",
            metaProjected.GetProperty("warnings").EnumerateArray()
                .Select(w => w.GetString()));

        var overHard = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", owner.AccessToken,
            new
            {
                windowDays = 30,
                totalDailyBudget = (googleCurrent + metaHardMax + 100m)
                    .ToString("F2", CultureInfo.InvariantCulture),
                mode = "custom",
                allocations = new[]
                {
                    new
                    {
                        channel = "google",
                        dailySpend = googleCurrent.ToString(
                            "F2", CultureInfo.InvariantCulture),
                    },
                    new
                    {
                        channel = "meta",
                        dailySpend = (metaHardMax + 100m).ToString(
                            "F2", CultureInfo.InvariantCulture),
                    },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, overHard.StatusCode);
    }

    [Fact]
    public async Task Validation_float_money_unknown_field_sum_mismatch()
    {
        var owner = await OwnerAsync();

        var floatMoney = await SendRawAsync(
            "/api/v1/simulations/project", owner.AccessToken,
            """{"windowDays":30,"totalDailyBudget":1000.00,"mode":"optimize"}""");
        Assert.Equal(HttpStatusCode.BadRequest, floatMoney.StatusCode);

        var tenantField = await SendRawAsync(
            "/api/v1/simulations/project", owner.AccessToken,
            """{"windowDays":30,"totalDailyBudget":"1000.00","mode":"optimize","organizationId":"00000000-0000-0000-0000-000000000000"}""");
        Assert.Equal(HttpStatusCode.BadRequest, tenantField.StatusCode);

        using var baseline = await BaselineAsync(owner.AccessToken);
        var total = baseline.RootElement
            .GetProperty("totalDailyBudget").GetString()!;
        var sumMismatch = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", owner.AccessToken,
            new
            {
                windowDays = 30,
                totalDailyBudget = total,
                mode = "custom",
                allocations = new[]
                {
                    new { channel = "google", dailySpend = "100.00" },
                    new { channel = "meta", dailySpend = "100.00" },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, sumMismatch.StatusCode);

        var badDays = await SendAsync(
            HttpMethod.Get, "/api/v1/simulations/baseline?days=45",
            owner.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, badDays.StatusCode);
    }

    [Fact]
    public async Task Viewer_reads_analyst_saves_rejects_audit_written()
    {
        var owner = await OwnerAsync();
        var analyst = await MemberTokenAsync(owner.OrganizationId, Role.Analyst);
        var viewer = await MemberTokenAsync(owner.OrganizationId, Role.Viewer);
        using var baseline = await BaselineAsync(viewer);
        var total = baseline.RootElement
            .GetProperty("totalDailyBudget").GetString()!;

        var viewerSave = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/scenarios", viewer,
            new
            {
                name = "Viewer attempt",
                windowDays = 30,
                totalDailyBudget = total,
                mode = "optimize",
            });
        Assert.Equal(HttpStatusCode.Forbidden, viewerSave.StatusCode);

        var saved = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/scenarios", analyst,
            new
            {
                name = "Optimal split",
                windowDays = 30,
                totalDailyBudget = total,
                mode = "optimize",
            });
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        using var savedJson = JsonDocument.Parse(
            await saved.Content.ReadAsStringAsync(Ct));
        var scenarioId = savedJson.RootElement.GetProperty("id").GetString()!;
        Assert.Equal("Saved", savedJson.RootElement
            .GetProperty("status").GetString());

        var rejected = await SendAsync(
            HttpMethod.Post,
            $"/api/v1/simulations/scenarios/{scenarioId}/reject", analyst);
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        using var rejectedJson = JsonDocument.Parse(
            await rejected.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Rejected", rejectedJson.RootElement
            .GetProperty("status").GetString());
        Assert.NotNull(rejectedJson.RootElement
            .GetProperty("decidedBy").GetString());

        // Idempotent repeat, opposite decision 409.
        var repeat = await SendAsync(
            HttpMethod.Post,
            $"/api/v1/simulations/scenarios/{scenarioId}/reject", analyst);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        var opposite = await SendAsync(
            HttpMethod.Post,
            $"/api/v1/simulations/scenarios/{scenarioId}/accept", analyst);
        Assert.Equal(HttpStatusCode.Conflict, opposite.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
        var actions = await db.AuditLogs
            .Where(a => a.Action.StartsWith("simulation."))
            .Select(a => a.Action)
            .ToListAsync(Ct);
        Assert.Equal(
            ["simulation.scenario_rejected", "simulation.scenario_saved"],
            actions.OrderBy(a => a).ToList());
    }

    [Fact]
    public async Task Cross_tenant_scenario_identical_404_and_no_org_403()
    {
        var ownerA = await OwnerAsync();
        var ownerB = await OwnerAsync();
        using var baseline = await BaselineAsync(ownerA.AccessToken);
        var total = baseline.RootElement
            .GetProperty("totalDailyBudget").GetString()!;
        var saved = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/scenarios", ownerA.AccessToken,
            new
            {
                name = "Org A scenario",
                windowDays = 30,
                totalDailyBudget = total,
                mode = "optimize",
            });
        using var savedJson = JsonDocument.Parse(
            await saved.Content.ReadAsStringAsync(Ct));
        var scenarioId = savedJson.RootElement.GetProperty("id").GetString()!;

        var crossTenant = await SendAsync(
            HttpMethod.Get,
            $"/api/v1/simulations/scenarios/{scenarioId}", ownerB.AccessToken);
        var nonexistent = await SendAsync(
            HttpMethod.Get,
            $"/api/v1/simulations/scenarios/{Guid.NewGuid()}", ownerB.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        using var crossJson = JsonDocument.Parse(
            await crossTenant.Content.ReadAsStringAsync(Ct));
        using var nonexistentJson = JsonDocument.Parse(
            await nonexistent.Content.ReadAsStringAsync(Ct));
        foreach (var field in new[] { "code", "title", "detail", "status" })
        {
            Assert.Equal(
                nonexistentJson.RootElement.GetProperty(field).GetRawText(),
                crossJson.RootElement.GetProperty(field).GetRawText());
        }

        // No-org token: registered user without an organization.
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
        var noOrg = await SendAsync(
            HttpMethod.Get, "/api/v1/simulations/baseline", noOrgToken);
        Assert.Equal(HttpStatusCode.Forbidden, noOrg.StatusCode);
        Assert.Contains(
            "tenant.forbidden",
            await noOrg.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Cache_hit_skips_refit_generation_bump_refits()
    {
        var owner = await OwnerAsync();
        var fitsBefore = _factory.Ai.FitCalls;
        using var first = await BaselineAsync(owner.AccessToken);
        using var second = await BaselineAsync(owner.AccessToken);
        Assert.Equal(fitsBefore + 1, _factory.Ai.FitCalls);
        Assert.Contains(
            _factory.Cache.Keys,
            key => key.Contains(
                owner.OrganizationId.ToString("D"),
                StringComparison.OrdinalIgnoreCase));

        _factory.Cache.BumpGeneration(owner.OrganizationId);
        using var third = await BaselineAsync(owner.AccessToken);
        Assert.Equal(fitsBefore + 2, _factory.Ai.FitCalls);
    }

    [Fact]
    public async Task Ai_unavailable_baseline_503_never_fabricated()
    {
        var owner = await OwnerAsync();
        _factory.Ai.Unavailable = true;
        var response = await SendAsync(
            HttpMethod.Get, "/api/v1/simulations/baseline?days=60",
            owner.AccessToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(
            "simulation.unavailable",
            await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Sparse_channel_low_confidence_optimizer_no_growth()
    {
        var owner = await OwnerAsync();
        _factory.History.UseSeededOrgA = false;
        var today = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        _factory.History.Scripted.Add(new ChannelHistory(
            Channel.Google,
            Enumerable.Range(0, 30).Select(i => new SimulationDailyRow(
                today.AddDays(-i), 1000m + i * 10, 3000m + i * 30, 20m))
                .ToList()));
        _factory.History.Scripted.Add(new ChannelHistory(
            Channel.Meta,
            Enumerable.Range(0, 5).Select(i => new SimulationDailyRow(
                today.AddDays(-i), 500m, 2500m, 10m)).ToList()));

        using var baseline = await BaselineAsync(owner.AccessToken);
        var channels = baseline.RootElement.GetProperty("channels")
            .EnumerateArray().ToList();
        var meta = channels.Single(
            c => c.GetProperty("channel").GetString() == "meta");
        Assert.Equal("low", meta.GetProperty("confidence").GetString());
        var total = baseline.RootElement
            .GetProperty("totalDailyBudget").GetString()!;
        var metaCurrent = Dec(meta, "currentDailySpend");

        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/simulations/project", owner.AccessToken,
            new { windowDays = 30, totalDailyBudget = total, mode = "optimize" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        var metaProjected = json.RootElement.GetProperty("channels")
            .EnumerateArray()
            .Single(c => c.GetProperty("channel").GetString() == "meta");
        Assert.True(Dec(metaProjected, "dailySpend") <= metaCurrent);
    }
}
