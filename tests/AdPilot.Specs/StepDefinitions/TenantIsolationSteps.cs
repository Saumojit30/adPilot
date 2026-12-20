using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Specs.Support;
using Microsoft.Extensions.DependencyInjection;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T3 tenant-isolation scenarios over the SQLite substitute host
/// (application barrier only, NOT RLS — see feature header).
/// </summary>
[Binding]
public sealed class TenantIsolationSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory = new();
    private readonly HttpClient _client;
    private string? _firstToken;
    private Guid _secondAccountId;
    private HttpResponseMessage? _lastResponse;
    private string _lastBody = string.Empty;

    public TenantIsolationSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    [Given("two organizations each with an ad account")]
    public async Task GivenTwoOrganizationsEachWithAnAdAccount()
    {
        var first = await RegisterWithOrgAsync("Spec Org A");
        var second = await RegisterWithOrgAsync("Spec Org B");
        _firstToken = first.Token;
        SeedAccount(first.OrganizationId, "Spec A account");
        _secondAccountId = SeedAccount(second.OrganizationId, "Spec B account");
    }

    [Given("a registered user with no organization")]
    public async Task GivenRegisteredUserWithNoOrganization()
    {
        var email = $"spec-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Spec User" });
        var login = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = Password });
        using var json = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        _firstToken = json.RootElement.GetProperty("accessToken").GetString();
    }

    [When("the first organization lists ad accounts")]
    [When("the user lists ad accounts")]
    public async Task WhenListAdAccounts()
    {
        _lastResponse = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/ad-accounts"));
        _lastBody = await _lastResponse.Content.ReadAsStringAsync();
    }

    [When("the first organization requests the second organization's account")]
    public async Task WhenRequestSecondOrganizationsAccount()
    {
        _lastResponse = await _client.SendAsync(Authorized(
            HttpMethod.Get, $"/api/v1/ad-accounts/{_secondAccountId}"));
        _lastBody = await _lastResponse.Content.ReadAsStringAsync();
    }

    [Then("only the first organization's account is returned")]
    public void ThenOnlyFirstOrganizationsAccount()
    {
        AssertStatus(HttpStatusCode.OK);
        if (!_lastBody.Contains("Spec A account")
            || _lastBody.Contains("Spec B account"))
        {
            throw new InvalidOperationException(
                $"Expected only Spec A account, got: {_lastBody}");
        }
    }

    [Then("no credential material is present")]
    public void ThenNoCredentialMaterial()
    {
        if (_lastBody.Contains("ciphertext")
            || _lastBody.Contains("encryptedCredential"))
        {
            throw new InvalidOperationException("Credential material leaked.");
        }
    }

    [Then("the response is 404 problem details")]
    public void Then404ProblemDetails()
    {
        AssertStatus(HttpStatusCode.NotFound);
        using var json = JsonDocument.Parse(_lastBody);
        if (json.RootElement.GetProperty("code").GetString() != "resource.not_found")
        {
            throw new InvalidOperationException("Expected resource.not_found.");
        }
    }

    [Then("the response is 403 with code {string}")]
    public void Then403WithCode(string code)
    {
        AssertStatus(HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(_lastBody);
        if (json.RootElement.GetProperty("code").GetString() != code)
        {
            throw new InvalidOperationException($"Expected code {code}.");
        }
    }

    private async Task<(string Token, Guid OrganizationId)> RegisterWithOrgAsync(
        string orgName)
    {
        var email = $"spec-{Guid.NewGuid():N}@example.com";
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Spec User" });
        var login = await _client.PostAsJsonAsync("/api/v1/auth/login",
            new { email, password = Password });
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/organizations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(
            new { name = orgName, reportingCurrency = "INR" });
        var created = await _client.SendAsync(request);
        using var createdJson = JsonDocument.Parse(
            await created.Content.ReadAsStringAsync());
        return (
            createdJson.RootElement.GetProperty("accessToken").GetString()!,
            Guid.Parse(createdJson.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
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
            EncryptedCredential = "ciphertext",
            Status = AdAccountStatus.Connected,
        };
        db.AdAccounts.Add(account);
        db.SaveChanges();
        return account.Id;
    }

    private HttpRequestMessage Authorized(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", _firstToken);
        return request;
    }

    private void AssertStatus(HttpStatusCode expected)
    {
        if (_lastResponse!.StatusCode != expected)
        {
            throw new InvalidOperationException(
                $"Expected {expected}, got {_lastResponse.StatusCode}: {_lastBody}");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
