using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Connectors;

/// <summary>
/// T5 connect/disconnect over HTTP on the SQLite substitute (FR-2.1,
/// US-2, design §5/§7): permission matrix, duplicate/reconnect,
/// credential wipe, purge, cross-tenant 404, audit rows, credential
/// absence from responses. RLS proof is CI Testcontainers.
/// </summary>
public sealed class AdAccountsConnectApiTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public AdAccountsConnectApiTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Session(string AccessToken, Guid OrganizationId);

    private async Task<(string Token, Guid UserId)> RegisterAndLoginAsync()
    {
        var email = $"user-{Guid.NewGuid():N}@example.com";
        var register = await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Test User" }, Ct);
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        using var registerJson = JsonDocument.Parse(
            await register.Content.ReadAsStringAsync(Ct));
        var userId = Guid.Parse(registerJson.RootElement
            .GetProperty("user").GetProperty("id").GetString()!);
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        return (loginJson.RootElement.GetProperty("accessToken").GetString()!,
            userId);
    }

    private async Task<Session> OwnerWithOrgAsync()
    {
        var (token, _) = await RegisterAndLoginAsync();
        var request = Authorized(HttpMethod.Post, "/api/v1/organizations", token,
            new { name = $"Org {Guid.NewGuid():N}", reportingCurrency = "INR" });
        var created = await _client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync(Ct));
        return new Session(
            json.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(json.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
    }

    /// <summary>Adds a member directly, then logs them in (role claim).</summary>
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
            var db = scope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            using var orgScope = tenantScope.BeginOrganization(organizationId);
            db.Memberships.Add(new Membership
            {
                UserId = userId,
                OrganizationId = organizationId,
                Role = role,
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

    private static object ConnectBody(
        string channel = "Google",
        string externalAccountId = "seed-org-a-google",
        string credential = "seed-credential-org-a-google") => new
        {
            channel,
            externalAccountId,
            credential,
        };

    private async Task<Guid> ConnectOkAsync(Session session)
    {
        var response = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/ad-accounts",
                session.AccessToken, ConnectBody()), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("seed-credential", body);
        Assert.DoesNotContain("credential", body, StringComparison.OrdinalIgnoreCase);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("Connected", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null,
            json.RootElement.GetProperty("lastSyncUtc").ValueKind);
        return Guid.Parse(json.RootElement.GetProperty("id").GetString()!);
    }

    private AdAccount StoredAccount(Guid organizationId, Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(organizationId);
        return db.AdAccounts.AsNoTracking().Single(a => a.Id == id);
    }

    [Fact]
    public async Task Owner_connects_stores_ciphertext_and_audits()
    {
        var owner = await OwnerWithOrgAsync();
        var id = await ConnectOkAsync(owner);

        var stored = StoredAccount(owner.OrganizationId, id);
        Assert.StartsWith("v1:", stored.EncryptedCredential);
        Assert.DoesNotContain("seed-credential", stored.EncryptedCredential);
        Assert.Equal("INR", stored.Currency);

        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
        var audit = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == "adaccount.connected")
            .ToListAsync(Ct);
        Assert.Single(audit);
        Assert.DoesNotContain("seed-credential", audit[0].DetailJson ?? "");
    }

    [Fact]
    public async Task Admin_connects_analyst_and_viewer_get_403()
    {
        var owner = await OwnerWithOrgAsync();
        var admin = await MemberAsync(owner.OrganizationId, Role.Admin);
        await ConnectOkAsync(admin);

        var analyst = await MemberAsync(owner.OrganizationId, Role.Analyst);
        var analystResponse = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/ad-accounts",
                analyst.AccessToken,
                ConnectBody("Meta", "seed-org-a-meta",
                    "seed-credential-org-a-meta")), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, analystResponse.StatusCode);
        Assert.Contains("auth.forbidden",
            await analystResponse.Content.ReadAsStringAsync(Ct));

        var viewer = await MemberAsync(owner.OrganizationId, Role.Viewer);
        var viewerResponse = await _client.SendAsync(
            Authorized(HttpMethod.Delete,
                $"/api/v1/ad-accounts/{Guid.NewGuid()}",
                viewer.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, viewerResponse.StatusCode);
    }

    [Fact]
    public async Task Duplicate_409_bad_credential_400_unknown_channel_400()
    {
        var owner = await OwnerWithOrgAsync();
        await ConnectOkAsync(owner);

        var duplicate = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/ad-accounts",
                owner.AccessToken, ConnectBody()), Ct);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Contains("adaccount.already_connected",
            await duplicate.Content.ReadAsStringAsync(Ct));

        var badCredential = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/ad-accounts",
                owner.AccessToken,
                ConnectBody("Meta", "seed-org-a-meta", "wrong-secret")), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badCredential.StatusCode);
        Assert.Contains("adaccount.credential_rejected",
            await badCredential.Content.ReadAsStringAsync(Ct));

        var unknownChannel = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/ad-accounts",
                owner.AccessToken,
                ConnectBody("TikTok", "ext-1", "secret")), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownChannel.StatusCode);
        var body = await unknownChannel.Content.ReadAsStringAsync(Ct);
        Assert.Contains("validation.failed", body);
        Assert.Contains("channel", body);
    }

    [Fact]
    public async Task Disconnect_wipes_credential_reconnect_rotates_purge_deletes()
    {
        var owner = await OwnerWithOrgAsync();
        var id = await ConnectOkAsync(owner);
        var firstCiphertext = StoredAccount(owner.OrganizationId, id)
            .EncryptedCredential;

        var disconnect = await _client.SendAsync(
            Authorized(HttpMethod.Delete, $"/api/v1/ad-accounts/{id}",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.NoContent, disconnect.StatusCode);
        var stored = StoredAccount(owner.OrganizationId, id);
        Assert.Equal(AdAccountStatus.Disconnected, stored.Status);
        Assert.Equal(string.Empty, stored.EncryptedCredential);

        var again = await _client.SendAsync(
            Authorized(HttpMethod.Delete, $"/api/v1/ad-accounts/{id}",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("adaccount.already_disconnected",
            await again.Content.ReadAsStringAsync(Ct));

        // Reconnect rotates: same account id, fresh ciphertext.
        var reconnectedId = await ConnectOkAsync(owner);
        Assert.Equal(id, reconnectedId);
        Assert.NotEqual(firstCiphertext,
            StoredAccount(owner.OrganizationId, id).EncryptedCredential);

        var purge = await _client.SendAsync(
            Authorized(HttpMethod.Delete,
                $"/api/v1/ad-accounts/{id}?purge=true",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.NoContent, purge.StatusCode);
        var get = await _client.SendAsync(
            Authorized(HttpMethod.Get, $"/api/v1/ad-accounts/{id}",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        using var orgScope = tenantScope.BeginOrganization(owner.OrganizationId);
        var actions = await db.AuditLogs.AsNoTracking()
            .Select(a => a.Action).ToListAsync(Ct);
        Assert.Contains("adaccount.disconnected", actions);
    }

    [Fact]
    public async Task Cross_tenant_disconnect_is_identical_404_and_unauthenticated_401()
    {
        var ownerA = await OwnerWithOrgAsync();
        var id = await ConnectOkAsync(ownerA);
        var ownerB = await OwnerWithOrgAsync();

        var cross = await _client.SendAsync(
            Authorized(HttpMethod.Delete, $"/api/v1/ad-accounts/{id}",
                ownerB.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        Assert.Contains("resource.not_found",
            await cross.Content.ReadAsStringAsync(Ct));
        // Account untouched.
        Assert.Equal(AdAccountStatus.Connected,
            StoredAccount(ownerA.OrganizationId, id).Status);

        var unauthenticated = await _client.PostAsJsonAsync(
            "/api/v1/ad-accounts", ConnectBody(), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }
}
