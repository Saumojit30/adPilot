using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Application.Seed;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Specs.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T6 US-3 scenarios over the SQLite substitute host (pipeline logic
/// only, NOT RLS — see feature header). The worker tick is the real
/// SyncScheduler resolved from the Api host's services.
/// </summary>
[Binding]
public sealed class IngestionSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory = new();
    private readonly HttpClient _client;

    private string _ownerToken = string.Empty;
    private Guid _organizationId;
    private Guid _accountId;
    private Guid _corruptedAccountId;
    private CanonicalMetric? _normalized;

    public IngestionSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    [Given("an organization owner with a connected seed Google account")]
    public async Task GivenOwnerWithAccount()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Spec Owner" });
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password });
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;

        var created = await SendAsync(HttpMethod.Post, "/api/v1/organizations",
            token, new { name = $"Spec Org {Guid.NewGuid():N}", reportingCurrency = "INR" });
        AssertStatus(created, HttpStatusCode.Created);
        using var orgJson = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync());
        _ownerToken = orgJson.RootElement.GetProperty("accessToken").GetString()!;
        _organizationId = Guid.Parse(orgJson.RootElement
            .GetProperty("organization").GetProperty("id").GetString()!);

        var connect = await SendAsync(HttpMethod.Post, "/api/v1/ad-accounts",
            _ownerToken, new
            {
                channel = "Google",
                externalAccountId = "seed-org-a-google",
                credential = "seed-credential-org-a-google",
            });
        AssertStatus(connect, HttpStatusCode.Created);
        using var connectJson = JsonDocument.Parse(
            await connect.Content.ReadAsStringAsync());
        _accountId = Guid.Parse(
            connectJson.RootElement.GetProperty("id").GetString()!);
    }

    [When("the owner queues a 60-day backfill and the worker tick runs")]
    [When("the owner queues the same backfill and the worker tick runs")]
    public async Task WhenQueueBackfillAndTick()
    {
        var to = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var from = to.AddDays(-59);
        var response = await SendAsync(
            HttpMethod.Post, $"/api/v1/ad-accounts/{_accountId}/sync",
            _ownerToken, new
            {
                from = from.ToString("yyyy-MM-dd"),
                to = to.ToString("yyyy-MM-dd"),
            });
        AssertStatus(response, HttpStatusCode.Accepted);
        await TickAsync();
    }

    [Then("the sync run succeeded with {int} rows")]
    public async Task ThenRunSucceededWithRows(int rows)
    {
        var run = await InOrgAsync(_organizationId, async db =>
            await db.SyncRuns.AsNoTracking()
                .OrderByDescending(r => r.StartedUtc).FirstAsync());
        if (run.Status != SyncRunStatus.Succeeded || run.RowsUpserted != rows)
        {
            throw new InvalidOperationException(
                $"Expected Succeeded/{rows}, got {run.Status}/{run.RowsUpserted} " +
                $"({run.Error}).");
        }
    }

    [Then("the metric row count is still {int}")]
    public async Task ThenMetricCountStill(int count)
    {
        var actual = await InOrgAsync(_organizationId, async db =>
            await db.DailyCampaignMetrics.CountAsync());
        if (actual != count)
        {
            throw new InvalidOperationException(
                $"Expected {count} metric rows, got {actual}.");
        }
    }

    [Given("a Google daily row with cost_micros {int}")]
    public void GivenGoogleRow(int costMicros)
    {
        _normalized = MetricNormalizer.Normalize(new RawDailyMetric(
            Channel.Google, "spec-campaign", new DateOnly(2026, 12, 1),
            $$"""{"cost_micros":{{costMicros}},"impressions":1000,"clicks":50,"conversions":2,"conversions_value":50,"currency":"INR"}"""));
    }

    [When("the row is normalized")]
    public void WhenNormalized()
    {
        // Normalization happened in Given (pure function); step exists
        // for scenario readability.
    }

    [Then("canonical spend is {decimal}")]
    public void ThenCanonicalSpend(decimal expected)
    {
        if (_normalized is null || _normalized.Spend != expected)
        {
            throw new InvalidOperationException(
                $"Expected spend {expected}, got {_normalized?.Spend}.");
        }
    }

    [Given("the seeded demo organizations")]
    public async Task GivenSeededOrgs()
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISeedService>()
            .RunAsync(CancellationToken.None);
    }

    [Given("one seeded account has a corrupted credential")]
    public async Task GivenCorruptedCredential()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var org = await db.Organizations.AsNoTracking()
            .SingleAsync(o => o.Name == "Org A");
        using var orgScope = tenantScope.BeginOrganization(org.Id);
        var account = await db.AdAccounts
            .SingleAsync(a => a.ExternalAccountId == "seed-org-a-google");
        account.EncryptedCredential = "v1:corrupted";
        _corruptedAccountId = account.Id;
        _organizationId = org.Id;
        await db.SaveChangesAsync();
    }

    [When("the worker tick runs")]
    public async Task WhenTickRuns() => await TickAsync();

    [Then("the other seeded accounts have metrics and a last-sync time")]
    public async Task ThenOthersUpdated()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        foreach (var org in await db.Organizations.AsNoTracking()
                     .Where(o => o.Name == "Org A" || o.Name == "Org B" || o.Name == "Org C").ToListAsync())
        {
            using var orgScope = tenantScope.BeginOrganization(org.Id);
            var accounts = await db.AdAccounts.AsNoTracking().ToListAsync();
            foreach (var account in accounts
                         .Where(a => a.Id != _corruptedAccountId))
            {
                if (account.LastSyncUtc is null)
                {
                    throw new InvalidOperationException(
                        $"{account.ExternalAccountId} has no last-sync time.");
                }
            }

            var metrics = await db.DailyCampaignMetrics.CountAsync();
            var expected = org.Id == _organizationId ? 360 : 720;
            if (metrics != expected)
            {
                throw new InvalidOperationException(
                    $"{org.Name}: expected {expected} metrics, got {metrics}.");
            }
        }
    }

    [Then("the corrupted account shows Error with no last-sync time")]
    public async Task ThenCorruptedShowsError()
    {
        var account = await InOrgAsync(_organizationId, async db =>
            await db.AdAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == _corruptedAccountId));
        if (account.Status != AdAccountStatus.Error
            || account.LastSyncUtc is not null
            || account.LastError is null)
        {
            throw new InvalidOperationException(
                $"Expected Error/null last-sync/error, got {account.Status}/" +
                $"{account.LastSyncUtc}/{account.LastError}.");
        }
    }

    // T10 US-6 steps (same factory/host as the ingestion scenarios).
    [Then("a High Spend alert exists with observed above expected")]
    public async Task ThenHighSpendAlert()
    {
        var response = await SendAsync(
            HttpMethod.Get, "/api/v1/anomalies?severity=High", _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        var spend = json.RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("metric").GetString() == "spend");
        var observed = decimal.Parse(
            spend.GetProperty("observed").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture);
        var expected = decimal.Parse(
            spend.GetProperty("expected").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture);
        if (observed <= expected
            || spend.GetProperty("explanation").GetString() is not { Length: > 0 })
        {
            throw new InvalidOperationException(
                $"Expected observed > expected with explanation, got {observed}/{expected}.");
        }
    }

    [Then("Org C has no alerts")]
    public async Task ThenOrgCHasNoAlerts()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var orgC = await db.Organizations.AsNoTracking()
            .SingleAsync(o => o.Name == "Org C");
        using var orgScope = tenantScope.BeginOrganization(orgC.Id);
        var count = await db.Anomalies.CountAsync();
        if (count != 0)
        {
            throw new InvalidOperationException(
                $"Org C noise/weekend controls must not alert, got {count}.");
        }
    }

    [When("the owner dismisses the Spend alert")]
    public async Task WhenOwnerDismissesSpendAlert()
    {
        var list = await SendAsync(
            HttpMethod.Get, "/api/v1/anomalies", _ownerToken);
        AssertStatus(list, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await list.Content.ReadAsStringAsync());
        var spend = json.RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("metric").GetString() == "spend");
        var id = spend.GetProperty("id").GetString();
        var dismiss = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{id}/dismiss", _ownerToken);
        AssertStatus(dismiss, HttpStatusCode.OK);
    }

    [When("the worker tick runs again")]
    public async Task WhenTickRunsAgain() => await TickAsync();

    [Then("the Spend alert is still Dismissed and no new Spend alert exists")]
    public async Task ThenSpendAlertStillDismissed()
    {
        var spendAlerts = await InOrgAsync(_organizationId, async db =>
            await db.Anomalies.AsNoTracking()
                .Where(a => a.MetricName == MetricName.Spend)
                .ToListAsync());
        if (spendAlerts.Count != 1
            || spendAlerts[0].Status != AnomalyStatus.Dismissed)
        {
            throw new InvalidOperationException(
                $"Expected one Dismissed Spend alert, got {spendAlerts.Count} " +
                $"({string.Join(",", spendAlerts.Select(a => a.Status))}).");
        }
    }

    private async Task TickAsync()
    {
        var scheduler = _factory.Services.GetRequiredService<SyncScheduler>();
        await scheduler.RunTickAsync(CancellationToken.None);
    }

    private async Task<T> InOrgAsync<T>(
        Guid orgId, Func<AdPilotDbContext, Task<T>> query)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        return await query(db);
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
                $"Expected {(int)expected}, got {(int)response.StatusCode}.");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
