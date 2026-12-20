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

namespace AdPilot.UnitTests.Tenancy;

/// <summary>
/// T3 task 6.3: sample tenant endpoint over HTTP on the SQLite
/// substitute (app-layer isolation + authorization proof only;
/// RLS/session-context proof is CI Testcontainers).
/// </summary>
public sealed class AdAccountsApiTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public AdAccountsApiTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private sealed record TenantUser(string AccessToken, Guid OrganizationId);

    private async Task<TenantUser> RegisterWithOrgAsync(string orgName)
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var ct = TestContext.Current.CancellationToken;
        var register = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Test User" }, ct);
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);

        var login = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = Password }, ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(ct));
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;

        var request = Authorized(HttpMethod.Post, "/api/v1/organizations", token);
        request.Content = JsonContent.Create(
            new { name = orgName, reportingCurrency = "INR" });
        var created = await _client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdJson = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync(ct));
        return new TenantUser(
            createdJson.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(createdJson.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
    }

    private async Task<string> RegisterWithoutOrgAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var ct = TestContext.Current.CancellationToken;
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Test User" }, ct);
        var login = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = Password }, ct);
        using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync(ct));
        return json.RootElement.GetProperty("accessToken").GetString()!;
    }

    private Guid SeedAccount(Guid organizationId, string displayName)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(organizationId);
        var account = new AdAccount
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            Channel = Channel.Google,
            ExternalAccountId = $"ext-{Guid.NewGuid():N}",
            DisplayName = displayName,
            Currency = "INR",
            EncryptedCredential = "super-secret-ciphertext",
            Status = AdAccountStatus.Connected,
            LastSyncUtc = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc),
        };
        db.AdAccounts.Add(account);
        db.SaveChanges();
        return account.Id;
    }

    private static HttpRequestMessage Authorized(
        HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    [Fact]
    public async Task List_returns_only_callers_tenant_accounts_without_credential()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RegisterWithOrgAsync("Org A");
        var b = await RegisterWithOrgAsync("Org B");
        SeedAccount(a.OrganizationId, "A account");
        SeedAccount(b.OrganizationId, "B account");

        var response = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/ad-accounts", a.AccessToken), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("A account", body);
        Assert.DoesNotContain("B account", body);
        Assert.DoesNotContain("super-secret-ciphertext", body);
        Assert.DoesNotContain("encryptedCredential", body);
    }

    [Fact]
    public async Task Cross_tenant_id_is_identical_404_to_nonexistent()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RegisterWithOrgAsync("Org A2");
        var b = await RegisterWithOrgAsync("Org B2");
        var bAccountId = SeedAccount(b.OrganizationId, "B2 account");

        var crossTenant = await _client.SendAsync(
            Authorized(HttpMethod.Get, $"/api/v1/ad-accounts/{bAccountId}",
                a.AccessToken), ct);
        var nonexistent = await _client.SendAsync(
            Authorized(HttpMethod.Get, $"/api/v1/ad-accounts/{Guid.NewGuid()}",
                a.AccessToken), ct);

        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nonexistent.StatusCode);
        // Identical apart from the per-request correlationId.
        using var crossJson = JsonDocument.Parse(
            await crossTenant.Content.ReadAsStringAsync(ct));
        using var missingJson = JsonDocument.Parse(
            await nonexistent.Content.ReadAsStringAsync(ct));
        foreach (var field in new[] { "type", "title", "status", "code", "detail" })
        {
            Assert.Equal(
                missingJson.RootElement.GetProperty(field).GetRawText(),
                crossJson.RootElement.GetProperty(field).GetRawText());
        }
    }

    [Fact]
    public async Task Detail_returns_own_account()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RegisterWithOrgAsync("Org A3");
        var accountId = SeedAccount(a.OrganizationId, "A3 account");

        var response = await _client.SendAsync(
            Authorized(HttpMethod.Get, $"/api/v1/ad-accounts/{accountId}",
                a.AccessToken), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("A3 account", body);
        Assert.Contains("\"channel\":\"google\"", body);
    }

    [Fact]
    public async Task No_org_token_is_403_tenant_forbidden_but_me_still_works()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await RegisterWithoutOrgAsync();

        var response = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/ad-accounts", token), ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("tenant.forbidden", json.RootElement.GetProperty("code").GetString());

        var me = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/me", token), ct);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task Client_supplied_org_id_is_ignored()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = await RegisterWithOrgAsync("Org A4");
        var b = await RegisterWithOrgAsync("Org B4");
        SeedAccount(a.OrganizationId, "A4 account");
        SeedAccount(b.OrganizationId, "B4 account");

        var request = Authorized(
            HttpMethod.Get,
            $"/api/v1/ad-accounts?organizationId={b.OrganizationId}&tenantId={b.OrganizationId}",
            a.AccessToken);
        request.Headers.Add("X-Organization-Id", b.OrganizationId.ToString());
        var response = await _client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("A4 account", body);
        Assert.DoesNotContain("B4 account", body);
    }

    [Fact]
    public async Task Unauthenticated_is_401_problem_details()
    {
        var response = await _client.GetAsync(
            "/api/v1/ad-accounts", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content
            .ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("auth.unauthorized", json.RootElement.GetProperty("code").GetString());
    }
}
