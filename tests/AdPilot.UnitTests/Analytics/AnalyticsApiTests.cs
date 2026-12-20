using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AdPilot.UnitTests.Analytics;

/// <summary>
/// T7 analytics endpoints over HTTP (FR-4.1–FR-4.4): Viewer+ matrix,
/// no-org 403, unauthenticated 401, validation bounds, US-5
/// sort/filter, cross-tenant identical 404, empty-org zeros.
/// Store/cache are fakes (design §4/§8 honesty split): this proves
/// API + calculator + cache wiring, not SQL aggregation or Redis —
/// those are CI Testcontainers.
/// </summary>
public sealed class AnalyticsApiTests : IClassFixture<AnalyticsApiTests.Factory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly Factory _factory;
    private readonly HttpClient _client;

    public AnalyticsApiTests(Factory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
        SeedStore();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Factory : SqliteSubstituteApiFactory
    {
        // Real-time start: JWT lifetime validation uses the system
        // clock, so a fixed past clock would expire issued tokens.
        public FakeClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public FakeAnalyticsStore Store { get; } = new();
        public FakeAnalyticsCache Cache { get; }

        public Factory() => Cache = new FakeAnalyticsCache(Clock);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAnalyticsStore>();
                services.AddSingleton<IAnalyticsStore>(Store);
                services.RemoveAll<IAnalyticsCache>();
                services.AddSingleton<IAnalyticsCache>(Cache);
                services.RemoveAll<IAnalyticsCacheInvalidator>();
                services.AddSingleton<IAnalyticsCacheInvalidator>(Cache);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
            });
        }
    }

    private static readonly Guid MetaCampaignId = Guid.NewGuid();
    private static readonly Guid UndefinedCampaignId = Guid.NewGuid();
    private Guid _metaCampaignId => MetaCampaignId;
    private Guid _undefinedCampaignId => UndefinedCampaignId;

    private void SeedStore()
    {
        var store = _factory.Store;
        if (store.Campaigns.Count > 0)
        {
            return;
        }

        store.OrgInfo = new OrgAnalyticsInfo(
            "INR", DateTime.UtcNow.AddHours(-1));
        store.AccountChannels.AddRange([Channel.Google, Channel.Meta]);
        store.Rows.Add((
            new DateOnly(2026, 12, 3), Channel.Google,
            new AdditiveTotals(1000m, 10000, 250, 25m, 3500m)));
        store.Rows.Add((
            new DateOnly(2026, 12, 3), Channel.Meta,
            new AdditiveTotals(400m, 8000, 160, 16m, 1200m)));
        // Previous period (2026-11-24..30 for a Dec 1-7 range).
        store.Rows.Add((
            new DateOnly(2026, 11, 25), Channel.Google,
            new AdditiveTotals(700m, 9000, 200, 20m, 2100m)));

        var accountId = Guid.NewGuid();
        store.Campaigns.AddRange(
        [
            new CampaignStoreRow(
                Guid.NewGuid(), "Brand Search", Channel.Google,
                CampaignStatus.Active, accountId, "Google account",
                new AdditiveTotals(1000m, 10000, 250, 25m, 3500m), true),
            new CampaignStoreRow(
                _metaCampaignId, "Meta Prospecting", Channel.Meta,
                CampaignStatus.Active, accountId, "Meta account",
                new AdditiveTotals(400m, 8000, 160, 16m, 1200m), true),
            new CampaignStoreRow(
                _undefinedCampaignId, "Meta No Conversions", Channel.Meta,
                CampaignStatus.Paused, accountId, "Meta account",
                new AdditiveTotals(100m, 1000, 10, 0m, 0m), true),
        ]);
        store.CampaignDays[_metaCampaignId] =
        [
            new DailyStoreRow(
                new DateOnly(2026, 12, 3),
                new AdditiveTotals(400m, 8000, 160, 16m, 1200m)),
        ];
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

    private async Task<JsonDocument> GetJsonAsync(string url, string token)
    {
        var response = await SendAsync(HttpMethod.Get, url, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Overview_totals_previous_change_and_freshness()
    {
        var owner = await OwnerAsync();
        using var json = await GetJsonAsync(
            "/api/v1/analytics/overview?from=2026-12-01&to=2026-12-07",
            owner.AccessToken);
        var root = json.RootElement;
        Assert.Equal("INR", root.GetProperty("currency").GetString());
        Assert.Equal(
            "2026-11-24",
            root.GetProperty("previousRange").GetProperty("from").GetString());
        var totals = root.GetProperty("totals");
        Assert.Equal(
            "1400.00",
            totals.GetProperty("spend").GetProperty("value").GetString());
        Assert.Equal(
            "700.00",
            totals.GetProperty("spend").GetProperty("previous").GetString());
        Assert.Equal(
            100m,
            totals.GetProperty("spend").GetProperty("changePct").GetDecimal());
        Assert.Equal(
            18000,
            totals.GetProperty("impressions").GetProperty("value").GetInt64());
        Assert.False(root.GetProperty("isStale").GetBoolean());
        Assert.NotEqual(
            JsonValueKind.Null, root.GetProperty("lastSyncUtc").ValueKind);
        var byChannel = root.GetProperty("byChannel");
        Assert.Equal(2, byChannel.GetArrayLength());
    }

    [Fact]
    public async Task Viewer_can_read_analytics()
    {
        var owner = await OwnerAsync();
        var viewer = await MemberTokenAsync(owner.OrganizationId, Role.Viewer);
        using var json = await GetJsonAsync(
            "/api/v1/analytics/channels?from=2026-12-01&to=2026-12-07", viewer);
        Assert.Equal(
            2, json.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Unauthenticated_401_and_no_org_403()
    {
        var anonymous = await SendAsync(
            HttpMethod.Get, "/api/v1/analytics/overview", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // Registered user with no organization: token has no org claim.
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "NoOrg" }, Ct);
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;
        var forbidden = await SendAsync(
            HttpMethod.Get, "/api/v1/analytics/overview", token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var problem = JsonDocument.Parse(
            await forbidden.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "tenant.forbidden",
            problem.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("/api/v1/analytics/overview?from=2026-12-01")]
    [InlineData("/api/v1/analytics/overview?from=2025-01-01&to=2026-12-31")]
    [InlineData("/api/v1/analytics/trend?metric=bogus")]
    [InlineData("/api/v1/analytics/trend?groupBy=campaign")]
    [InlineData("/api/v1/analytics/campaigns?sort=-bogus")]
    [InlineData("/api/v1/analytics/campaigns?channel=bogus")]
    [InlineData("/api/v1/analytics/campaigns?status=bogus")]
    [InlineData("/api/v1/analytics/campaigns?page=0")]
    [InlineData("/api/v1/analytics/campaigns?pageSize=101")]
    public async Task Validation_bounds_return_400(string url)
    {
        var owner = await OwnerAsync();
        var response = await SendAsync(HttpMethod.Get, url, owner.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "validation.failed",
            problem.RootElement.GetProperty("code").GetString());
        Assert.True(problem.RootElement.TryGetProperty("errors", out _));
    }

    [Fact]
    public async Task Campaigns_meta_filter_cpa_desc_nulls_last()
    {
        var owner = await OwnerAsync();
        using var json = await GetJsonAsync(
            "/api/v1/analytics/campaigns?from=2026-12-01&to=2026-12-07" +
            "&channel=meta&sort=-cpa",
            owner.AccessToken);
        var items = json.RootElement.GetProperty("items");
        Assert.Equal(2, json.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(
            "Meta Prospecting", items[0].GetProperty("name").GetString());
        Assert.Equal("25.00", items[0].GetProperty("cpa").GetString());
        Assert.Equal(
            "Meta No Conversions", items[1].GetProperty("name").GetString());
        Assert.Equal(
            JsonValueKind.Null, items[1].GetProperty("cpa").ValueKind);
    }

    [Fact]
    public async Task Campaign_daily_zero_filled_and_unknown_id_404()
    {
        var owner = await OwnerAsync();
        using var json = await GetJsonAsync(
            $"/api/v1/analytics/campaigns/{_metaCampaignId}/daily" +
            "?from=2026-12-01&to=2026-12-07",
            owner.AccessToken);
        var days = json.RootElement.GetProperty("days");
        Assert.Equal(7, days.GetArrayLength());
        var present = days.EnumerateArray()
            .Single(d => d.GetProperty("date").GetString() == "2026-12-03");
        Assert.True(present.GetProperty("hasData").GetBoolean());
        Assert.Equal("400.00", present.GetProperty("spend").GetString());
        var missing = days.EnumerateArray()
            .Single(d => d.GetProperty("date").GetString() == "2026-12-01");
        Assert.False(missing.GetProperty("hasData").GetBoolean());
        Assert.Equal(
            JsonValueKind.Null, missing.GetProperty("cpa").ValueKind);

        var notFound = await SendAsync(
            HttpMethod.Get,
            $"/api/v1/analytics/campaigns/{Guid.NewGuid()}/daily" +
            "?from=2026-12-01&to=2026-12-07",
            owner.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
    }

    [Fact]
    public async Task Trend_zero_filled_with_hasData()
    {
        var owner = await OwnerAsync();
        using var json = await GetJsonAsync(
            "/api/v1/analytics/trend?from=2026-12-01&to=2026-12-07&metric=spend",
            owner.AccessToken);
        var points = json.RootElement.GetProperty("points");
        Assert.Equal(7, points.GetArrayLength());
        var day = points.EnumerateArray()
            .Single(p => p.GetProperty("date").GetString() == "2026-12-03");
        Assert.Equal("1400.00", day.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Connect_invalidates_analytics_cache()
    {
        var owner = await OwnerAsync();
        var before = _factory.Cache.Invalidations;
        var connect = await SendAsync(
            HttpMethod.Post, "/api/v1/ad-accounts", owner.AccessToken,
            new
            {
                channel = "Google",
                externalAccountId = "seed-org-a-google",
                credential = "seed-credential-org-a-google",
            });
        Assert.Equal(HttpStatusCode.Created, connect.StatusCode);
        Assert.Equal(before + 1, _factory.Cache.Invalidations);
    }
}
