using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Anomalies;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Anomalies;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Anomalies;

/// <summary>
/// T10 alerts API over HTTP (FR-5.2/5.3, design §6): Viewer read /
/// write 403, Analyst write (first Analyst != Viewer split),
/// acknowledge/snooze/dismiss state machine with idempotent repeats
/// and 409 on dismissed, lazy snooze expiry, cross-tenant identical
/// 404, no-org 403, filters/paging, decimal strings, audit rows.
/// SQLite substitute: endpoint logic only, never RLS (CI proves).
/// </summary>
public sealed class AnomaliesApiTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public AnomaliesApiTests(SqliteSubstituteApiFactory factory)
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

    private async Task<Guid> SeedAnomalyAsync(
        Guid orgId,
        AnomalyStatus status = AnomalyStatus.Open,
        Severity severity = Severity.High,
        DateOnly? metricDate = null,
        DateTime? snoozedUntilUtc = null)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(orgId);
        var account = new AdAccount
        {
            Id = Guid.NewGuid(), OrganizationId = orgId,
            Channel = Channel.Google,
            ExternalAccountId = $"ext-{Guid.NewGuid():N}",
            DisplayName = "Test", Currency = "INR",
            EncryptedCredential = "v1:test",
            Status = AdAccountStatus.Connected,
        };
        var campaign = new Campaign
        {
            Id = Guid.NewGuid(), OrganizationId = orgId,
            AdAccountId = account.Id, Channel = Channel.Google,
            ExternalCampaignId = $"camp-{Guid.NewGuid():N}",
            Name = "Brand Search", Status = CampaignStatus.Active,
        };
        var anomaly = new Anomaly
        {
            Id = Guid.NewGuid(), OrganizationId = orgId,
            CampaignId = campaign.Id, MetricName = MetricName.Spend,
            MetricDate = metricDate ?? new DateOnly(2026, 12, 7),
            Observed = 18900.5m, Expected = 6100.25m, Score = 7.4m,
            Severity = severity, Status = status,
            Explanation = "Spend was 3.1 times the 14-day median of 6100.25 (robust score 7.4).",
            SnoozedUntilUtc = snoozedUntilUtc,
        };
        db.AdAccounts.Add(account);
        db.Campaigns.Add(campaign);
        db.Anomalies.Add(anomaly);
        await db.SaveChangesAsync(Ct);
        return anomaly.Id;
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
    public async Task Viewer_reads_but_cannot_write_analyst_writes()
    {
        var owner = await OwnerAsync();
        var anomalyId = await SeedAnomalyAsync(owner.OrganizationId);
        var viewer = await MemberTokenAsync(owner.OrganizationId, Role.Viewer);
        var analyst = await MemberTokenAsync(owner.OrganizationId, Role.Analyst);

        using var list = await GetJsonAsync("/api/v1/anomalies", viewer);
        var item = Assert.Single(
            list.RootElement.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal("spend", item.GetProperty("metric").GetString());
        Assert.Equal("google", item.GetProperty("channel").GetString());
        Assert.Equal("Brand Search", item.GetProperty("campaignName").GetString());
        Assert.Equal("18900.5000", item.GetProperty("observed").GetString());
        Assert.Equal("6100.2500", item.GetProperty("expected").GetString());
        Assert.Equal("7.4000", item.GetProperty("score").GetString());
        Assert.Equal("High", item.GetProperty("severity").GetString());
        Assert.Equal("Open", item.GetProperty("status").GetString());

        var viewerWrite = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/acknowledge", viewer);
        Assert.Equal(HttpStatusCode.Forbidden, viewerWrite.StatusCode);

        var analystWrite = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/acknowledge", analyst);
        Assert.Equal(HttpStatusCode.OK, analystWrite.StatusCode);
        using var ackJson = JsonDocument.Parse(
            await analystWrite.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "Acknowledged", ackJson.RootElement.GetProperty("status").GetString());
        Assert.NotEqual(
            JsonValueKind.Null,
            ackJson.RootElement.GetProperty("resolvedBy").ValueKind);
    }

    [Fact]
    public async Task Lifecycle_state_machine_idempotent_and_409()
    {
        var owner = await OwnerAsync();
        var anomalyId = await SeedAnomalyAsync(owner.OrganizationId);
        var analyst = await MemberTokenAsync(owner.OrganizationId, Role.Analyst);

        // Snooze, then acknowledge from snoozed.
        var snooze = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/snooze", analyst,
            new { snoozeUntilUtc = DateTime.UtcNow.AddDays(2) });
        Assert.Equal(HttpStatusCode.OK, snooze.StatusCode);

        var ack = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/acknowledge", analyst);
        Assert.Equal(HttpStatusCode.OK, ack.StatusCode);
        // Idempotent repeat.
        var ackAgain = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/acknowledge", analyst);
        Assert.Equal(HttpStatusCode.OK, ackAgain.StatusCode);

        var dismiss = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/dismiss", analyst);
        Assert.Equal(HttpStatusCode.OK, dismiss.StatusCode);
        var dismissAgain = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/dismiss", analyst);
        Assert.Equal(HttpStatusCode.OK, dismissAgain.StatusCode);

        // Dismissed ack/snooze -> 409 anomaly.already_dismissed.
        var ackDismissed = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/acknowledge", analyst);
        Assert.Equal(HttpStatusCode.Conflict, ackDismissed.StatusCode);
        using var problem = JsonDocument.Parse(
            await ackDismissed.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "anomaly.already_dismissed",
            problem.RootElement.GetProperty("code").GetString());
        var snoozeDismissed = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/snooze", analyst,
            new { snoozeUntilUtc = DateTime.UtcNow.AddDays(1) });
        Assert.Equal(HttpStatusCode.Conflict, snoozeDismissed.StatusCode);

        // Audit: snoozed + acknowledged + dismissed exactly once each.
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
        foreach (var action in new[]
                 {
                     AuditActions.AnomalySnoozed,
                     AuditActions.AnomalyAcknowledged,
                     AuditActions.AnomalyDismissed,
                 })
        {
            Assert.Equal(1, await db.AuditLogs.CountAsync(
                a => a.Action == action, Ct));
        }
    }

    [Fact]
    public async Task Snooze_validation_and_lazy_expiry()
    {
        var owner = await OwnerAsync();
        var anomalyId = await SeedAnomalyAsync(owner.OrganizationId);
        var analyst = await MemberTokenAsync(owner.OrganizationId, Role.Analyst);

        var past = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/snooze", analyst,
            new { snoozeUntilUtc = DateTime.UtcNow.AddDays(-1) });
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        var tooFar = await SendAsync(
            HttpMethod.Post, $"/api/v1/anomalies/{anomalyId}/snooze", analyst,
            new { snoozeUntilUtc = DateTime.UtcNow.AddDays(91) });
        Assert.Equal(HttpStatusCode.BadRequest, tooFar.StatusCode);

        // Expired snooze reads as Open and filters as Open.
        var expiredId = await SeedAnomalyAsync(
            owner.OrganizationId, AnomalyStatus.Snoozed,
            snoozedUntilUtc: DateTime.UtcNow.AddHours(-1));
        using var open = await GetJsonAsync(
            "/api/v1/anomalies?status=Open", analyst);
        var openIds = open.RootElement.GetProperty("items")
            .EnumerateArray()
            .Select(i => Guid.Parse(i.GetProperty("id").GetString()!))
            .ToList();
        Assert.Contains(expiredId, openIds);
        var expiredItem = open.RootElement.GetProperty("items")
            .EnumerateArray()
            .Single(i => Guid.Parse(i.GetProperty("id").GetString()!) == expiredId);
        Assert.Equal("Open", expiredItem.GetProperty("status").GetString());
        using var snoozed = await GetJsonAsync(
            "/api/v1/anomalies?status=Snoozed", analyst);
        Assert.Equal(
            0, snoozed.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Cross_tenant_identical_404_and_no_org_403()
    {
        var ownerA = await OwnerAsync();
        var ownerB = await OwnerAsync();
        var anomalyId = await SeedAnomalyAsync(ownerA.OrganizationId);

        var crossTenant = await SendAsync(
            HttpMethod.Post,
            $"/api/v1/anomalies/{anomalyId}/acknowledge", ownerB.AccessToken);
        var unknown = await SendAsync(
            HttpMethod.Post,
            $"/api/v1/anomalies/{Guid.NewGuid()}/acknowledge", ownerB.AccessToken);
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var crossJson = JsonDocument.Parse(
            await crossTenant.Content.ReadAsStringAsync(Ct));
        using var unknownJson = JsonDocument.Parse(
            await unknown.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            unknownJson.RootElement.GetProperty("code").GetString(),
            crossJson.RootElement.GetProperty("code").GetString());
        Assert.Equal(
            unknownJson.RootElement.GetProperty("detail").GetString(),
            crossJson.RootElement.GetProperty("detail").GetString());

        // Org B list is empty: detector output invisible across tenants.
        using var listB = await GetJsonAsync("/api/v1/anomalies", ownerB.AccessToken);
        Assert.Equal(0, listB.RootElement.GetProperty("total").GetInt32());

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
        var forbidden = await SendAsync(
            HttpMethod.Get, "/api/v1/anomalies", noOrgToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var anonymous = await SendAsync(HttpMethod.Get, "/api/v1/anomalies", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    private sealed class ThrowingAuditWriter : IAuditWriter
    {
        public object Stage(AuditEntry entry) =>
            throw new InvalidOperationException("audit store down");

        public void Unstage(object staged) { }

        public Task WriteAsync(AuditEntry entry, CancellationToken ct) =>
            throw new InvalidOperationException("audit store down");
    }

    [Fact]
    public async Task Audit_failure_is_fail_closed_no_state_change()
    {
        var owner = await OwnerAsync();
        var anomalyId = await SeedAnomalyAsync(owner.OrganizationId);

        using (var scope = _factory.Services.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
            var store = new EfAnomalyStore(db, new ThrowingAuditWriter());
            var audit = AuditEntry.Create(
                owner.OrganizationId, Guid.NewGuid(),
                AuditActions.AnomalyAcknowledged, anomalyId.ToString(),
                RequestAuditContext.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.TransitionAsync(
                    anomalyId, AnomalyStatus.Acknowledged, null,
                    Guid.NewGuid(), DateTime.UtcNow, audit, Ct));
        }

        using var readScope = _factory.Services.CreateScope();
        var readTenant = readScope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var readDb = readScope.ServiceProvider
            .GetRequiredService<AdPilotDbContext>();
        using var readOrg = readTenant.BeginOrganization(owner.OrganizationId);
        var anomaly = await readDb.Anomalies.AsNoTracking()
            .SingleAsync(a => a.Id == anomalyId, Ct);
        Assert.Equal(AnomalyStatus.Open, anomaly.Status);
    }

    [Fact]
    public async Task Filters_paging_sort_and_validation()
    {
        var owner = await OwnerAsync();
        await SeedAnomalyAsync(
            owner.OrganizationId, severity: Severity.Medium,
            metricDate: new DateOnly(2026, 12, 5));
        await SeedAnomalyAsync(
            owner.OrganizationId, severity: Severity.High,
            metricDate: new DateOnly(2026, 12, 7));
        await SeedAnomalyAsync(
            owner.OrganizationId, AnomalyStatus.Dismissed,
            metricDate: new DateOnly(2026, 12, 6));

        using var all = await GetJsonAsync("/api/v1/anomalies", owner.AccessToken);
        Assert.Equal(3, all.RootElement.GetProperty("total").GetInt32());
        var dates = all.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("metricDate").GetString()).ToList();
        Assert.Equal(["2026-12-07", "2026-12-06", "2026-12-05"], dates);

        using var high = await GetJsonAsync(
            "/api/v1/anomalies?severity=High", owner.AccessToken);
        Assert.Equal(2, high.RootElement.GetProperty("total").GetInt32());

        using var range = await GetJsonAsync(
            "/api/v1/anomalies?from=2026-12-06&to=2026-12-07", owner.AccessToken);
        Assert.Equal(2, range.RootElement.GetProperty("total").GetInt32());

        using var page = await GetJsonAsync(
            "/api/v1/anomalies?page=2&pageSize=2", owner.AccessToken);
        Assert.Equal(
            1, page.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(3, page.RootElement.GetProperty("total").GetInt32());

        foreach (var url in new[]
                 {
                     "/api/v1/anomalies?status=Bogus",
                     "/api/v1/anomalies?severity=Bogus",
                     "/api/v1/anomalies?from=2026-12-01",
                     "/api/v1/anomalies?from=2025-01-01&to=2026-12-31",
                     "/api/v1/anomalies?page=0",
                     "/api/v1/anomalies?pageSize=101",
                     "/api/v1/anomalies?campaignId=nope",
                 })
        {
            var response = await SendAsync(HttpMethod.Get, url, owner.AccessToken);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }
}
