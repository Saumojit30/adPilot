using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Domain;
using AdPilot.Specs.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T7 US-4/US-5 scenarios over HTTP with a fake aggregation store +
/// fake cache injected (design §8 honesty split): metric definitions
/// and endpoint behaviour locally; SQL values/RLS/Redis in CI.
/// </summary>
[Binding]
public sealed class AnalyticsSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly AnalyticsFactory _factory = new();
    private readonly HttpClient _client;
    private string _ownerToken = string.Empty;
    private JsonDocument? _overview;
    private JsonDocument? _trendTotal;
    private JsonDocument? _trendSplit;
    private JsonDocument? _campaigns;
    private JsonDocument? _daily;

    public AnalyticsSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _overview?.Dispose();
        _trendTotal?.Dispose();
        _trendSplit?.Dispose();
        _campaigns?.Dispose();
        _daily?.Dispose();
        _factory.Dispose();
    }

    private sealed class StubStore : IAnalyticsStore
    {
        public OrgAnalyticsInfo OrgInfo { get; set; } =
            new("INR", DateTime.UtcNow.AddHours(-1));
        public Guid MetaCampaignId { get; } = Guid.NewGuid();

        private static readonly (DateOnly Date, Channel Channel, AdditiveTotals Totals)[] Rows =
        [
            (new DateOnly(2026, 12, 3), Channel.Google,
                new AdditiveTotals(1000m, 10000, 250, 25m, 3500m)),
            (new DateOnly(2026, 12, 3), Channel.Meta,
                new AdditiveTotals(400m, 8000, 160, 16m, 1200m)),
            (new DateOnly(2026, 11, 25), Channel.Google,
                new AdditiveTotals(700m, 9000, 200, 20m, 2100m)),
        ];

        public Task<OrgAnalyticsInfo> GetOrgInfoAsync(CancellationToken ct) =>
            Task.FromResult(OrgInfo);

        public Task<OverviewStoreData> GetOverviewAsync(
            DateRange range, DateRange previous, CancellationToken ct) =>
            Task.FromResult(new OverviewStoreData(
                [Channel.Google, Channel.Meta],
                Group(range), Group(previous)));

        public Task<IReadOnlyList<TrendStoreRow>> GetTrendAsync(
            DateRange range, bool groupByChannel, CancellationToken ct)
        {
            var inRange = Rows.Where(
                r => r.Date >= range.From && r.Date <= range.To);
            IReadOnlyList<TrendStoreRow> result = groupByChannel
                ? inRange.GroupBy(r => (r.Date, r.Channel))
                    .Select(g => new TrendStoreRow(
                        g.Key.Date, g.Key.Channel,
                        g.Aggregate(AdditiveTotals.Zero, (a, r) => a.Plus(r.Totals))))
                    .ToList()
                : inRange.GroupBy(r => r.Date)
                    .Select(g => new TrendStoreRow(
                        g.Key, null,
                        g.Aggregate(AdditiveTotals.Zero, (a, r) => a.Plus(r.Totals))))
                    .ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<ChannelTotalsRow>> GetChannelsAsync(
            DateRange range, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ChannelTotalsRow>>(Group(range));

        public Task<CampaignStorePage> GetCampaignsAsync(
            CampaignQuery query, CancellationToken ct)
        {
            var accountId = Guid.NewGuid();
            var campaigns = new List<CampaignStoreRow>
            {
                new(Guid.NewGuid(), "Brand Search", Channel.Google,
                    CampaignStatus.Active, accountId, "Google account",
                    new AdditiveTotals(1000m, 10000, 250, 25m, 3500m), true),
                new(MetaCampaignId, "Meta Prospecting", Channel.Meta,
                    CampaignStatus.Active, accountId, "Meta account",
                    new AdditiveTotals(400m, 8000, 160, 16m, 1200m), true),
                new(Guid.NewGuid(), "Meta No Conversions", Channel.Meta,
                    CampaignStatus.Paused, accountId, "Meta account",
                    new AdditiveTotals(100m, 1000, 10, 0m, 0m), true),
            };
            var filtered = campaigns.Where(c =>
                query.Channel is null || c.Channel == query.Channel);
            var sorted = MetricCalculator.SortCampaigns(
                filtered, query.SortField, query.Descending);
            return Task.FromResult(new CampaignStorePage(
                sorted.Skip((query.Page - 1) * query.PageSize)
                    .Take(query.PageSize).ToList(),
                sorted.Count));
        }

        public Task<CampaignDailyStoreData?> GetCampaignDailyAsync(
            Guid campaignId, DateRange range, CancellationToken ct)
        {
            if (campaignId != MetaCampaignId)
            {
                return Task.FromResult<CampaignDailyStoreData?>(null);
            }

            var header = new CampaignHeaderDto(
                MetaCampaignId, "Meta Prospecting", "meta", "Active",
                Guid.NewGuid(), "Meta account");
            IReadOnlyList<DailyStoreRow> days =
            [
                new(new DateOnly(2026, 12, 3),
                    new AdditiveTotals(400m, 8000, 160, 16m, 1200m)),
            ];
            return Task.FromResult<CampaignDailyStoreData?>(
                new CampaignDailyStoreData(header, days));
        }

        private static List<ChannelTotalsRow> Group(DateRange range) =>
            Rows.Where(r => r.Date >= range.From && r.Date <= range.To)
                .GroupBy(r => r.Channel)
                .Select(g => new ChannelTotalsRow(
                    g.Key,
                    g.Aggregate(AdditiveTotals.Zero, (a, r) => a.Plus(r.Totals)),
                    true))
                .ToList();
    }

    private sealed class StubCache : IAnalyticsCache, IAnalyticsCacheInvalidator
    {
        private readonly Dictionary<string, string> _entries = [];
        private readonly Dictionary<Guid, long> _generations = [];

        public Task<AnalyticsCacheEntry> GetAsync(
            Guid organizationId, string endpoint, string canonicalParams,
            CancellationToken ct)
        {
            var generation = Generation(organizationId);
            var key = AnalyticsCacheKey.Build(
                organizationId, generation, endpoint, canonicalParams);
            return Task.FromResult(new AnalyticsCacheEntry(
                _entries.TryGetValue(key, out var value) ? value : null,
                generation));
        }

        public Task SetAsync(
            Guid organizationId, long generation, string endpoint,
            string canonicalParams, string value, CancellationToken ct)
        {
            _entries[AnalyticsCacheKey.Build(
                organizationId, generation, endpoint, canonicalParams)] = value;
            return Task.CompletedTask;
        }

        public Task InvalidateAsync(Guid organizationId, CancellationToken ct)
        {
            _generations[organizationId] = Generation(organizationId) + 1;
            return Task.CompletedTask;
        }

        private long Generation(Guid organizationId) =>
            _generations.TryGetValue(organizationId, out var g) ? g : 0;
    }

    private sealed class AnalyticsFactory : SqliteSubstituteApiFactory
    {
        public StubStore Store { get; } = new();
        public StubCache Cache { get; } = new();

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
            });
        }
    }

    [Given("an organization owner and seeded analytics data")]
    public async Task GivenOwner()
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
        _ownerToken = orgJson.RootElement.GetProperty("accessToken").GetString()!;
    }

    [Given("the last successful sync was over 36 hours ago")]
    public void GivenStale()
    {
        _factory.Store.OrgInfo = new OrgAnalyticsInfo(
            "INR", DateTime.UtcNow.AddHours(-40));
    }

    [When("the owner requests the overview for 2026-12-01 to 2026-12-07")]
    public async Task WhenOverview()
    {
        _overview = await GetJsonAsync(
            "/api/v1/analytics/overview?from=2026-12-01&to=2026-12-07");
    }

    [Then("spend is {string} with previous {string} and changePct {int}")]
    public void ThenSpend(string value, string previous, int changePct)
    {
        var spend = _overview!.RootElement
            .GetProperty("totals").GetProperty("spend");
        AssertEqual(value, spend.GetProperty("value").GetString());
        AssertEqual(previous, spend.GetProperty("previous").GetString());
        AssertEqual(changePct, spend.GetProperty("changePct").GetInt32());
    }

    [Then("the data is not stale")]
    public void ThenNotStale() =>
        AssertEqual(false, _overview!.RootElement.GetProperty("isStale").GetBoolean());

    [Then("isStale is true")]
    public void ThenStale() =>
        AssertEqual(true, _overview!.RootElement.GetProperty("isStale").GetBoolean());

    [When("the owner requests the spend trend split by channel")]
    public async Task WhenTrend()
    {
        _trendTotal = await GetJsonAsync(
            "/api/v1/analytics/trend?from=2026-12-01&to=2026-12-07&metric=spend");
        _trendSplit = await GetJsonAsync(
            "/api/v1/analytics/trend?from=2026-12-01&to=2026-12-07" +
            "&metric=spend&groupBy=channel");
    }

    [Then("each day's channel values sum to the ungrouped total")]
    public void ThenSplitSums()
    {
        foreach (var point in _trendTotal!.RootElement
                     .GetProperty("points").EnumerateArray())
        {
            var date = point.GetProperty("date").GetString();
            var channelSum = _trendSplit!.RootElement
                .GetProperty("series").EnumerateArray()
                .SelectMany(s => s.GetProperty("points").EnumerateArray())
                .Where(p => p.GetProperty("date").GetString() == date)
                .Sum(p => decimal.Parse(p.GetProperty("value").GetString()!));
            AssertEqual(
                decimal.Parse(point.GetProperty("value").GetString()!),
                channelSum);
        }
    }

    [Then("missing days are zero-filled with hasData false")]
    public void ThenZeroFilled()
    {
        var points = _trendTotal!.RootElement.GetProperty("points");
        AssertEqual(7, points.GetArrayLength());
        var missing = points.EnumerateArray()
            .Single(p => p.GetProperty("date").GetString() == "2026-12-01");
        AssertEqual("0.00", missing.GetProperty("value").GetString());
        AssertEqual(false, missing.GetProperty("hasData").GetBoolean());
    }

    [When("the owner sorts campaigns by CPA descending filtered to Meta")]
    public async Task WhenCampaigns()
    {
        _campaigns = await GetJsonAsync(
            "/api/v1/analytics/campaigns?from=2026-12-01&to=2026-12-07" +
            "&channel=meta&sort=-cpa");
    }

    [Then("only Meta campaigns appear, highest CPA first, null CPA last")]
    public void ThenCampaignOrder()
    {
        var items = _campaigns!.RootElement.GetProperty("items");
        AssertEqual(2, items.GetArrayLength());
        AssertEqual(
            "Meta Prospecting", items[0].GetProperty("name").GetString());
        AssertEqual(
            JsonValueKind.Null, items[1].GetProperty("cpa").ValueKind);
    }

    [When("the owner opens the Meta campaign daily view")]
    public async Task WhenDaily()
    {
        _daily = await GetJsonAsync(
            $"/api/v1/analytics/campaigns/{_factory.Store.MetaCampaignId}/daily" +
            "?from=2026-12-01&to=2026-12-07");
    }

    [Then("7 daily rows appear with the seeded day present")]
    public void ThenDaily()
    {
        var days = _daily!.RootElement.GetProperty("days");
        AssertEqual(7, days.GetArrayLength());
        var present = days.EnumerateArray()
            .Single(d => d.GetProperty("date").GetString() == "2026-12-03");
        AssertEqual(true, present.GetProperty("hasData").GetBoolean());
        AssertEqual("400.00", present.GetProperty("spend").GetString());
    }

    private async Task<JsonDocument> GetJsonAsync(string url)
    {
        var response = await SendAsync(HttpMethod.Get, url, _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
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
}
