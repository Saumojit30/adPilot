using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AdPilot.UnitTests.Identity;

/// <summary>
/// T2 acceptance over HTTP against the SQLite substitute DB (see
/// SqliteSubstituteApiFactory: proves endpoint/token logic, NOT RLS).
/// </summary>
public sealed class IdentityApiTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public IdentityApiTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private static string UniqueEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private async Task<HttpResponseMessage> RegisterAsync(string email, string password = Password) =>
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password, displayName = "Test User" },
            TestContext.Current.CancellationToken);

    private async Task<JsonDocument> LoginAsync(string email, string password = Password)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private async Task<JsonDocument> RegisterAndLoginAsync(string email)
    {
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(email)).StatusCode);
        return await LoginAsync(email);
    }

    private HttpRequestMessage Authorized(HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static JsonDocument DecodePayload(string jwt)
    {
        var payload = jwt.Split('.')[1];
        var json = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(payload));
        return JsonDocument.Parse(json);
    }

    [Fact]
    public async Task Health_live_still_answers_on_test_host()
    {
        var response = await _client.GetAsync(
            "/api/v1/health/live", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("X-Correlation-Id"));
    }

    [Fact]
    public async Task Register_then_login_then_me_shows_user_without_organization()
    {
        var email = UniqueEmail();
        using var login = await RegisterAndLoginAsync(email);
        var root = login.RootElement;
        Assert.Equal(900, root.GetProperty("expiresInSeconds").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("activeOrganization").ValueKind);
        Assert.Equal(0, root.GetProperty("memberships").GetArrayLength());
        // T8 decision 6: no active org -> no permissions.
        Assert.Equal(0, root.GetProperty("permissions").GetArrayLength());

        var accessToken = root.GetProperty("accessToken").GetString()!;
        using var payload = DecodePayload(accessToken);
        Assert.True(payload.RootElement.TryGetProperty("sub", out _));
        Assert.False(payload.RootElement.TryGetProperty("org_id", out _));

        var me = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/me", accessToken),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        using var meJson = JsonDocument.Parse(
            await me.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(email, meJson.RootElement.GetProperty("user")
            .GetProperty("email").GetString());
    }

    [Fact]
    public async Task Weak_password_is_400_with_password_field_error()
    {
        var response = await RegisterAsync(UniqueEmail(), "weak");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("validation.failed", json.RootElement.GetProperty("code").GetString());
        Assert.True(json.RootElement.GetProperty("errors")
            .TryGetProperty("password", out _));
    }

    [Fact]
    public async Task Duplicate_email_is_409()
    {
        var email = UniqueEmail();
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(email)).StatusCode);
        var second = await RegisterAsync(email);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        using var json = JsonDocument.Parse(
            await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("auth.email_taken", json.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Wrong_password_and_unknown_email_get_identical_generic_401()
    {
        var email = UniqueEmail();
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(email)).StatusCode);

        var wrongPassword = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = "Wr0ng!passw0rd" },
            TestContext.Current.CancellationToken);
        var unknownEmail = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = UniqueEmail(), password = "Wr0ng!passw0rd" },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        using var a = JsonDocument.Parse(await wrongPassword.Content
            .ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var b = JsonDocument.Parse(await unknownEmail.Content
            .ReadAsStringAsync(TestContext.Current.CancellationToken));
        foreach (var field in new[] { "code", "title", "detail", "status" })
        {
            Assert.Equal(
                a.RootElement.GetProperty(field).GetRawText(),
                b.RootElement.GetProperty(field).GetRawText());
        }

        Assert.Equal("auth.invalid_credentials",
            a.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_revokes_whole_chain()
    {
        using var login = await RegisterAndLoginAsync(UniqueEmail());
        var firstRefresh = login.RootElement.GetProperty("refreshToken").GetString()!;

        var rotated = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new { refreshToken = firstRefresh }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        using var rotatedJson = JsonDocument.Parse(
            await rotated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var secondRefresh = rotatedJson.RootElement.GetProperty("refreshToken").GetString()!;
        Assert.NotEqual(firstRefresh, secondRefresh);

        // Reuse of the rotated-out token: 401 reuse, chain revoked.
        var reuse = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new { refreshToken = firstRefresh }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        using var reuseJson = JsonDocument.Parse(
            await reuse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("auth.refresh_reuse_detected",
            reuseJson.RootElement.GetProperty("code").GetString());

        // The current token in the chain is dead too.
        var afterRevoke = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new { refreshToken = secondRefresh }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_refresh_token_and_is_idempotent()
    {
        using var login = await RegisterAndLoginAsync(UniqueEmail());
        var accessToken = login.RootElement.GetProperty("accessToken").GetString()!;
        var refreshToken = login.RootElement.GetProperty("refreshToken").GetString()!;

        var logout = Authorized(HttpMethod.Post, "/api/v1/auth/logout", accessToken);
        logout.Content = JsonContent.Create(new { refreshToken });
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.SendAsync(logout, TestContext.Current.CancellationToken)).StatusCode);

        var refresh = await _client.PostAsJsonAsync("/api/v1/auth/refresh",
            new { refreshToken }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        var logoutAgain = Authorized(HttpMethod.Post, "/api/v1/auth/logout", accessToken);
        logoutAgain.Content = JsonContent.Create(new { refreshToken });
        Assert.Equal(HttpStatusCode.NoContent,
            (await _client.SendAsync(logoutAgain, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Create_organization_makes_caller_owner_with_scoped_token()
    {
        var email = UniqueEmail();
        using var login = await RegisterAndLoginAsync(email);
        var accessToken = login.RootElement.GetProperty("accessToken").GetString()!;

        var create = Authorized(HttpMethod.Post, "/api/v1/organizations", accessToken);
        create.Content = JsonContent.Create(new
        {
            name = "Acme Retail",
            reportingCurrency = "inr",
            sensitivity = "High",
        });
        var response = await _client.SendAsync(create, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var orgId = json.RootElement.GetProperty("organization")
            .GetProperty("id").GetString();
        Assert.Equal("INR", json.RootElement.GetProperty("organization")
            .GetProperty("reportingCurrency").GetString());
        Assert.Equal("Owner", json.RootElement.GetProperty("activeOrganization")
            .GetProperty("role").GetString());

        var scopedToken = json.RootElement.GetProperty("accessToken").GetString()!;
        using var payload = DecodePayload(scopedToken);
        Assert.Equal(orgId, payload.RootElement.GetProperty("org_id").GetString());
        Assert.Equal("Owner", payload.RootElement.GetProperty("role").GetString());

        var me = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/me", scopedToken),
            TestContext.Current.CancellationToken);
        using var meJson = JsonDocument.Parse(
            await me.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(orgId, meJson.RootElement.GetProperty("activeOrganization")
            .GetProperty("id").GetString());
        Assert.Equal(1, meJson.RootElement.GetProperty("memberships").GetArrayLength());
        // T8 decision 6: Owner permissions come from the server map.
        var permissions = meJson.RootElement.GetProperty("permissions")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("analytics.read", permissions);
        Assert.Contains("members.remove", permissions);
        Assert.Contains("audit.read", permissions);
    }

    [Fact]
    public async Task Active_organization_at_login_is_earliest_and_deterministic()
    {
        var email = UniqueEmail();
        using var login = await RegisterAndLoginAsync(email);
        var accessToken = login.RootElement.GetProperty("accessToken").GetString()!;

        async Task<string> CreateOrgAsync(string name)
        {
            var request = Authorized(HttpMethod.Post, "/api/v1/organizations", accessToken);
            request.Content = JsonContent.Create(
                new { name, reportingCurrency = "USD" });
            var response = await _client.SendAsync(
                request, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content
                .ReadAsStringAsync(TestContext.Current.CancellationToken));
            accessToken = json.RootElement.GetProperty("accessToken").GetString()!;
            return json.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!;
        }

        var firstOrg = await CreateOrgAsync("First Org");
        var secondOrg = await CreateOrgAsync("Second Org");
        Assert.NotEqual(firstOrg, secondOrg);

        // Pin creation order in the substitute DB so the earliest-org
        // rule is tested, not timestamp resolution.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
            var first = db.Organizations.Single(o => o.Id == Guid.Parse(firstOrg));
            var second = db.Organizations.Single(o => o.Id == Guid.Parse(secondOrg));
            first.CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            second.CreatedUtc = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
            db.SaveChanges();
        }

        for (var i = 0; i < 2; i++)
        {
            using var relogin = await LoginAsync(email);
            Assert.Equal(firstOrg, relogin.RootElement
                .GetProperty("activeOrganization").GetProperty("id").GetString());
            Assert.Equal(2, relogin.RootElement.GetProperty("memberships").GetArrayLength());
        }
    }

    [Fact]
    public async Task Expired_or_missing_access_token_is_401_problem_details()
    {
        var missing = await _client.GetAsync(
            "/api/v1/me", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        var expired = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "adpilot",
            Audience = "adpilot-api",
            IssuedAt = DateTime.UtcNow.AddMinutes(-30),
            NotBefore = DateTime.UtcNow.AddMinutes(-30),
            Expires = DateTime.UtcNow.AddMinutes(-15),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = Guid.NewGuid().ToString(),
            },
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(SqliteSubstituteApiFactory.TestSigningKey)),
                SecurityAlgorithms.HmacSha256),
        });
        var response = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/me", expired),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("auth.unauthorized", json.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Login_rate_limit_returns_429_after_five_attempts()
    {
        var email = UniqueEmail();
        Assert.Equal(HttpStatusCode.Created, (await RegisterAsync(email)).StatusCode);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var response = await _client.PostAsJsonAsync("/api/v1/auth/login",
                new { email, password = "Wr0ng!passw0rd" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var sixth = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = Password }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, sixth.StatusCode);
        using var json = JsonDocument.Parse(
            await sixth.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("auth.rate_limited", json.RootElement.GetProperty("code").GetString());
    }
}
