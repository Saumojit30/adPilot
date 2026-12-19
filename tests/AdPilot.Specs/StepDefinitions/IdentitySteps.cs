using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Specs.Support;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// Identity BDD scenarios over the SQLite substitute host (see
/// SqliteSubstituteApiFactory: endpoint/token logic only, NOT RLS).
/// </summary>
[Binding]
public sealed class IdentitySteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory = new();
    private readonly HttpClient _client;
    private readonly string _email = $"spec-{Guid.NewGuid():N}@example.com";
    private HttpResponseMessage? _lastResponse;
    private string? _accessToken;

    public IdentitySteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    [Given("a new user registers")]
    public async Task GivenANewUserRegisters()
    {
        _lastResponse = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email = _email, password = Password, displayName = "Spec User" });
        AssertStatus(HttpStatusCode.Created);
    }

    [When("a new user registers with a weak password")]
    public async Task WhenRegisterWithWeakPassword()
    {
        _lastResponse = await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email = _email, password = "weak", displayName = "Spec User" });
    }

    [Given("the user logs in")]
    [When("the user logs in")]
    public async Task WhenTheUserLogsIn()
    {
        _lastResponse = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = _email, password = Password });
        AssertStatus(HttpStatusCode.OK);
        using var json = await ReadJsonAsync(_lastResponse);
        _accessToken = json.RootElement.GetProperty("accessToken").GetString();
    }

    [When("the user logs in with a wrong password")]
    public async Task WhenLoginWithWrongPassword()
    {
        _lastResponse = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = _email, password = "Wr0ng!passw0rd" });
    }

    [When("the user creates an organization")]
    public async Task WhenCreateOrganization()
    {
        var request = Authorized(HttpMethod.Post, "/api/v1/organizations");
        request.Content = JsonContent.Create(
            new { name = "Spec Org", reportingCurrency = "INR" });
        _lastResponse = await _client.SendAsync(request);
        AssertStatus(HttpStatusCode.Created);
        using var json = await ReadJsonAsync(_lastResponse);
        _accessToken = json.RootElement.GetProperty("accessToken").GetString();
    }

    [Then("login returns access and refresh tokens")]
    public async Task ThenLoginReturnsTokens()
    {
        using var json = await ReadJsonAsync(_lastResponse!);
        if (string.IsNullOrEmpty(json.RootElement.GetProperty("accessToken").GetString()) ||
            string.IsNullOrEmpty(json.RootElement.GetProperty("refreshToken").GetString()))
        {
            throw new InvalidOperationException("Login did not return both tokens.");
        }
    }

    [Then(@"GET \/me shows that user with no active organization")]
    public async Task ThenMeShowsUserWithoutOrganization()
    {
        using var json = await GetMeAsync();
        var email = json.RootElement.GetProperty("user").GetProperty("email").GetString();
        if (email != _email ||
            json.RootElement.GetProperty("activeOrganization").ValueKind != JsonValueKind.Null)
        {
            throw new InvalidOperationException("GET /me did not show the expected user.");
        }
    }

    [Then("registration is rejected with a password field error")]
    public async Task ThenWeakPasswordRejected()
    {
        AssertStatus(HttpStatusCode.BadRequest);
        using var json = await ReadJsonAsync(_lastResponse!);
        if (json.RootElement.GetProperty("code").GetString() != "validation.failed" ||
            !json.RootElement.GetProperty("errors").TryGetProperty("password", out _))
        {
            throw new InvalidOperationException("Expected validation.failed with password error.");
        }
    }

    [Then("login fails with code {string}")]
    public async Task ThenLoginFailsWithCode(string code)
    {
        AssertStatus(HttpStatusCode.Unauthorized);
        using var json = await ReadJsonAsync(_lastResponse!);
        if (json.RootElement.GetProperty("code").GetString() != code)
        {
            throw new InvalidOperationException($"Expected code {code}.");
        }
    }

    [Then("they are its Owner")]
    public async Task ThenTheyAreOwner()
    {
        using var json = await ReadJsonAsync(_lastResponse!);
        if (json.RootElement.GetProperty("activeOrganization")
                .GetProperty("role").GetString() != "Owner")
        {
            throw new InvalidOperationException("Creator is not Owner.");
        }
    }

    [Then(@"GET \/me lists the Owner membership")]
    public async Task ThenMeListsOwnerMembership()
    {
        using var json = await GetMeAsync();
        var memberships = json.RootElement.GetProperty("memberships");
        if (memberships.GetArrayLength() != 1 ||
            memberships[0].GetProperty("role").GetString() != "Owner")
        {
            throw new InvalidOperationException("GET /me does not list one Owner membership.");
        }
    }

    private async Task<JsonDocument> GetMeAsync()
    {
        var response = await _client.SendAsync(Authorized(HttpMethod.Get, "/api/v1/me"));
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"GET /me returned {response.StatusCode}.");
        }

        return await ReadJsonAsync(response);
    }

    private HttpRequestMessage Authorized(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _accessToken);
        return request;
    }

    private void AssertStatus(HttpStatusCode expected)
    {
        if (_lastResponse!.StatusCode != expected)
        {
            throw new InvalidOperationException(
                $"Expected {expected}, got {_lastResponse.StatusCode}.");
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
