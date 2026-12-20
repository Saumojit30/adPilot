using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Specs.Support;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T5 US-2 scenarios over the SQLite substitute host (use-case logic
/// only, NOT RLS — see feature header).
/// </summary>
[Binding]
public sealed class ConnectorSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory = new();
    private readonly HttpClient _client;

    private string _ownerToken = string.Empty;
    private string _analystToken = string.Empty;
    private Guid _accountId;
    private HttpResponseMessage? _lastResponse;
    private string _lastBody = string.Empty;

    public ConnectorSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    [Given("an organization owner for connectors")]
    public async Task GivenOrganizationOwner()
    {
        var owner = await RegisterWithOrgAsync();
        _ownerToken = owner.Token;
    }

    [Given("an organization with an Analyst member")]
    public async Task GivenOrganizationWithAnalyst()
    {
        var owner = await RegisterWithOrgAsync();
        _ownerToken = owner.Token;
        var analystEmail = UniqueEmail();
        var inviteToken = await InviteAsync(owner.Token, analystEmail, "Analyst");
        var analyst = await RegisterAndLoginAsync(analystEmail);
        var accept = await SendAsync(HttpMethod.Post,
            $"/api/v1/invitations/{inviteToken}/accept", analyst);
        AssertStatus(accept, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(_lastBody);
        _analystToken = json.RootElement.GetProperty("accessToken").GetString()!;
    }

    [Given("the owner has connected the seed Google account")]
    public async Task GivenOwnerConnected()
    {
        await WhenOwnerConnectsGoogle();
        AssertStatus(_lastResponse!, HttpStatusCode.Created);
    }

    [When("the owner connects the seed Google account")]
    public async Task WhenOwnerConnectsGoogle()
    {
        _lastResponse = await SendAsync(
            HttpMethod.Post, "/api/v1/ad-accounts", _ownerToken,
            new
            {
                channel = "Google",
                externalAccountId = "seed-org-a-google",
                credential = "seed-credential-org-a-google",
            });
        if (_lastResponse.StatusCode == HttpStatusCode.Created)
        {
            using var json = JsonDocument.Parse(_lastBody);
            _accountId = Guid.Parse(
                json.RootElement.GetProperty("id").GetString()!);
        }
    }

    [When("the Analyst connects the seed Meta account")]
    public async Task WhenAnalystConnects()
    {
        _lastResponse = await SendAsync(
            HttpMethod.Post, "/api/v1/ad-accounts", _analystToken,
            new
            {
                channel = "Meta",
                externalAccountId = "seed-org-a-meta",
                credential = "seed-credential-org-a-meta",
            });
    }

    [When("the owner disconnects the account")]
    public async Task WhenOwnerDisconnects()
    {
        _lastResponse = await SendAsync(
            HttpMethod.Delete, $"/api/v1/ad-accounts/{_accountId}", _ownerToken);
    }

    [Then("the connector response is {int}")]
    public void ThenResponseIs(int status) =>
        AssertStatus(_lastResponse!, (HttpStatusCode)status);

    [Then("the connector response is {int} with code {string}")]
    public void ThenResponseIsWithCode(int status, string code)
    {
        AssertStatus(_lastResponse!, (HttpStatusCode)status);
        if (!_lastBody.Contains(code, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected code {code} in body: {_lastBody}");
        }
    }

    [Then("the response contains no credential")]
    public void ThenNoCredential()
    {
        if (_lastBody.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || _lastBody.Contains("seed-credential", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Credential leaked in response: {_lastBody}");
        }
    }

    [Then("the account appears as {word}")]
    public async Task ThenAccountAppearsAs(string status)
    {
        var response = await SendAsync(
            HttpMethod.Get, "/api/v1/ad-accounts", _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        if (!_lastBody.Contains(
                $"\"status\":\"{status}\"", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected status {status} in list: {_lastBody}");
        }
    }

    [Then("no ad account is listed")]
    public async Task ThenNoAccountListed()
    {
        var response = await SendAsync(
            HttpMethod.Get, "/api/v1/ad-accounts", _analystToken);
        AssertStatus(response, HttpStatusCode.OK);
        if (_lastBody.Trim() != "[]")
        {
            throw new InvalidOperationException(
                $"Expected empty account list: {_lastBody}");
        }
    }

    private static string UniqueEmail() =>
        $"user-{Guid.NewGuid():N}@example.com";

    private async Task<(string Token, Guid OrganizationId)> RegisterWithOrgAsync()
    {
        var token = await RegisterAndLoginAsync(UniqueEmail());
        var created = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations", token,
            new { name = $"Spec Org {Guid.NewGuid():N}", reportingCurrency = "INR" });
        AssertStatus(created, HttpStatusCode.Created);
        using var json = JsonDocument.Parse(_lastBody);
        return (
            json.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(json.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
    }

    private async Task<string> RegisterAndLoginAsync(string email)
    {
        var register = await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Spec User" });
        AssertStatus(register, HttpStatusCode.Created);
        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password });
        AssertStatus(login, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("accessToken").GetString()!;
    }

    private async Task<string> InviteAsync(
        string ownerToken, string email, string role)
    {
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations/current/invitations",
            ownerToken, new { email, role });
        AssertStatus(response, HttpStatusCode.Created);
        using var json = JsonDocument.Parse(_lastBody);
        var acceptUrl = json.RootElement.GetProperty("acceptUrl").GetString()!;
        // .../invitations/{token}/accept
        return acceptUrl.Split('/')[2];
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

        var response = await _client.SendAsync(request);
        _lastBody = await response.Content.ReadAsStringAsync();
        return response;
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
