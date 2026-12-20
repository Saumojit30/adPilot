using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Ingestion;

/// <summary>
/// T6 sync endpoints over HTTP on the SQLite substitute (FR-3.1,
/// decision 3): 202 + idempotent double-queue, Analyst/Viewer 403,
/// cross-tenant identical 404, disconnected 409, validation,
/// sync-runs listing. Execution itself is executor/scheduler tests.
/// </summary>
public sealed class SyncApiTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public SyncApiTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Session(string AccessToken, Guid OrganizationId);

    private async Task<Session> OwnerWithConnectedAccountAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Owner" }, Ct);
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;

        var created = await _client.SendAsync(Authorized(
            HttpMethod.Post, "/api/v1/organizations", token,
            new { name = $"Org {Guid.NewGuid():N}", reportingCurrency = "INR" }), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var orgJson = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync(Ct));
        var session = new Session(
            orgJson.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(orgJson.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));

        var connect = await _client.SendAsync(Authorized(
            HttpMethod.Post, "/api/v1/ad-accounts", session.AccessToken,
            new
            {
                channel = "Google",
                externalAccountId = "seed-org-a-google",
                credential = "seed-credential-org-a-google",
            }), Ct);
        Assert.Equal(HttpStatusCode.Created, connect.StatusCode);
        return session;
    }

    private async Task<Guid> AccountIdAsync(Session session)
    {
        var response = await _client.SendAsync(Authorized(
            HttpMethod.Get, "/api/v1/ad-accounts", session.AccessToken), Ct);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(Ct));
        return Guid.Parse(json.RootElement[0].GetProperty("id").GetString()!);
    }

    private async Task<Session> MemberAsync(Guid organizationId, Role role)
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
        return new Session(
            loginJson.RootElement.GetProperty("accessToken").GetString()!,
            organizationId);
    }

    private static HttpRequestMessage Authorized(
        HttpMethod method, string url, string accessToken, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    [Fact]
    public async Task Owner_queues_sync_202_double_queue_same_run()
    {
        var owner = await OwnerWithConnectedAccountAsync();
        var accountId = await AccountIdAsync(owner);

        var first = await _client.SendAsync(Authorized(
            HttpMethod.Post, $"/api/v1/ad-accounts/{accountId}/sync",
            owner.AccessToken, new { }), Ct);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        using var firstJson = JsonDocument.Parse(
            await first.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Queued",
            firstJson.RootElement.GetProperty("status").GetString());
        var runId = firstJson.RootElement.GetProperty("id").GetString();

        var second = await _client.SendAsync(Authorized(
            HttpMethod.Post, $"/api/v1/ad-accounts/{accountId}/sync",
            owner.AccessToken, new { }), Ct);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        using var secondJson = JsonDocument.Parse(
            await second.Content.ReadAsStringAsync(Ct));
        Assert.Equal(runId, secondJson.RootElement.GetProperty("id").GetString());

        var runs = await _client.SendAsync(Authorized(
            HttpMethod.Get, $"/api/v1/ad-accounts/{accountId}/sync-runs",
            owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.OK, runs.StatusCode);
        using var runsJson = JsonDocument.Parse(
            await runs.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1, runsJson.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Analyst_and_viewer_cannot_queue_or_list_sync()
    {
        var owner = await OwnerWithConnectedAccountAsync();
        var accountId = await AccountIdAsync(owner);
        foreach (var role in new[] { Role.Analyst, Role.Viewer })
        {
            var member = await MemberAsync(owner.OrganizationId, role);
            var post = await _client.SendAsync(Authorized(
                HttpMethod.Post, $"/api/v1/ad-accounts/{accountId}/sync",
                member.AccessToken, new { }), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            var get = await _client.SendAsync(Authorized(
                HttpMethod.Get, $"/api/v1/ad-accounts/{accountId}/sync-runs",
                member.AccessToken), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        }
    }

    [Fact]
    public async Task Cross_tenant_account_is_identical_404()
    {
        var owner = await OwnerWithConnectedAccountAsync();
        var accountId = await AccountIdAsync(owner);
        var other = await OwnerWithConnectedAccountAsync();

        var crossTenant = await _client.SendAsync(Authorized(
            HttpMethod.Post, $"/api/v1/ad-accounts/{accountId}/sync",
            other.AccessToken, new { }), Ct);
        var nonexistent = await _client.SendAsync(Authorized(
            HttpMethod.Post, $"/api/v1/ad-accounts/{Guid.NewGuid()}/sync",
            other.AccessToken, new { }), Ct);
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nonexistent.StatusCode);
        var crossBody = await crossTenant.Content.ReadAsStringAsync(Ct);
        var missingBody = await nonexistent.Content.ReadAsStringAsync(Ct);
        Assert.Contains("resource.not_found", crossBody);
        Assert.Contains("resource.not_found", missingBody);
    }

    [Fact]
    public async Task Disconnected_account_sync_is_409_and_validation_400()
    {
        var owner = await OwnerWithConnectedAccountAsync();
        var accountId = await AccountIdAsync(owner);

        var invalid = await _client.SendAsync(Authorized(
            HttpMethod.Post, $"/api/v1/ad-accounts/{accountId}/sync",
            owner.AccessToken,
            new { from = "2026-12-10", to = "2026-12-01" }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("validation.failed",
            await invalid.Content.ReadAsStringAsync(Ct));

        var disconnect = await _client.SendAsync(Authorized(
            HttpMethod.Delete, $"/api/v1/ad-accounts/{accountId}",
            owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.NoContent, disconnect.StatusCode);

        var sync = await _client.SendAsync(Authorized(
            HttpMethod.Post, $"/api/v1/ad-accounts/{accountId}/sync",
            owner.AccessToken, new { }), Ct);
        Assert.Equal(HttpStatusCode.Conflict, sync.StatusCode);
        Assert.Contains("adaccount.not_connected",
            await sync.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Unauthenticated_sync_is_401()
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/ad-accounts/{Guid.NewGuid()}/sync", new { }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
