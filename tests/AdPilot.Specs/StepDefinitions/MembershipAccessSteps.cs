using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Specs.Support;
using Reqnroll;

namespace AdPilot.Specs.StepDefinitions;

/// <summary>
/// T4 US-1 + invitation lifecycle scenarios over the SQLite substitute
/// host (use-case logic only, NOT RLS — see feature header).
/// </summary>
[Binding]
public sealed class MembershipAccessSteps : IDisposable
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory = new();
    private readonly HttpClient _client;

    private string _userEmail = string.Empty;
    private string _userToken = string.Empty;
    private string _userRefresh = string.Empty;
    private Guid _orgAId;
    private Guid _orgBId;
    private string _ownerToken = string.Empty;
    private string _viewerToken = string.Empty;
    private string _inviteeEmail = string.Empty;
    private string _inviteeToken = string.Empty;
    private HttpResponseMessage? _lastResponse;
    private string _lastBody = string.Empty;

    public MembershipAccessSteps()
    {
        _factory.EnsureDatabaseCreated();
        _client = _factory.CreateClient();
    }

    [Given("a user who owns Org A and is an Analyst in Org B")]
    public async Task GivenUserOwnsAAnalystInB()
    {
        // Org A created first so earliest-org login lands there.
        var user = await RegisterWithOrgAsync("Spec Org A");
        _userEmail = user.Email;
        _orgAId = user.OrganizationId;
        var orgBOwner = await RegisterWithOrgAsync("Spec Org B");
        _orgBId = orgBOwner.OrganizationId;
        var inviteToken = await InviteAsync(orgBOwner.Token, _userEmail, "Analyst");
        var accept = await SendAsync(HttpMethod.Post,
            $"/api/v1/invitations/{inviteToken}/accept", user.Token);
        AssertStatus(accept, HttpStatusCode.OK);

        var login = await LoginAsync(_userEmail);
        _userToken = login.Token;
        _userRefresh = login.RefreshToken;
    }

    [Given("a user who owns Org A only")]
    public async Task GivenUserOwnsAOnly()
    {
        var user = await RegisterWithOrgAsync("Spec Org A");
        _userEmail = user.Email;
        _userToken = user.Token;
        _userRefresh = user.RefreshToken;
        _orgAId = user.OrganizationId;
        var other = await RegisterWithOrgAsync("Spec Org B");
        _orgBId = other.OrganizationId;
    }

    [Given("an organization with a Viewer member")]
    public async Task GivenOrganizationWithViewer()
    {
        var owner = await RegisterWithOrgAsync("Spec Org");
        _ownerToken = owner.Token;
        _orgAId = owner.OrganizationId;
        _inviteeEmail = UniqueEmail();
        var inviteToken = await InviteAsync(owner.Token, _inviteeEmail, "Viewer");
        var viewer = await RegisterAndLoginAsync(_inviteeEmail);
        var accept = await SendAsync(HttpMethod.Post,
            $"/api/v1/invitations/{inviteToken}/accept", viewer.Token);
        AssertStatus(accept, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(_lastBody);
        _viewerToken = json.RootElement.GetProperty("accessToken").GetString()!;
    }

    [Given("an organization owner")]
    public async Task GivenOrganizationOwner()
    {
        var owner = await RegisterWithOrgAsync("Spec Org");
        _ownerToken = owner.Token;
        _orgAId = owner.OrganizationId;
    }

    [When("the user switches to Org B")]
    [When("the user tries to switch to another organization")]
    public async Task WhenSwitch()
    {
        _lastResponse = await SendAsync(
            HttpMethod.Post, "/api/v1/auth/switch-organization", _userToken,
            new { organizationId = _orgBId, refreshToken = _userRefresh });
    }

    [When("the Viewer invites someone")]
    public async Task WhenViewerInvites()
    {
        _lastResponse = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations/current/invitations",
            _viewerToken, new { email = UniqueEmail(), role = "Viewer" });
    }

    [When("the owner invites an Analyst and that person accepts")]
    public async Task WhenOwnerInvitesAnalystWhoAccepts()
    {
        _inviteeEmail = UniqueEmail();
        var inviteToken = await InviteAsync(_ownerToken, _inviteeEmail, "Analyst");
        var invitee = await RegisterAndLoginAsync(_inviteeEmail);
        _lastResponse = await SendAsync(HttpMethod.Post,
            $"/api/v1/invitations/{inviteToken}/accept", invitee.Token);
        using var json = JsonDocument.Parse(_lastBody);
        _inviteeToken = json.RootElement.GetProperty("accessToken").GetString()!;
    }

    [Then("the active organization is Org B with role Analyst")]
    public void ThenActiveOrganizationIsBAnalyst()
    {
        AssertStatus(_lastResponse!, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(_lastBody);
        var active = json.RootElement.GetProperty("activeOrganization");
        if (active.GetProperty("id").GetString() != _orgBId.ToString()
            || active.GetProperty("role").GetString() != "Analyst")
        {
            throw new InvalidOperationException(
                $"Expected Org B/Analyst active, got: {_lastBody}");
        }

        _userRefresh = json.RootElement.GetProperty("refreshToken").GetString()!;
    }

    [Then("refresh keeps Org B active")]
    public async Task ThenRefreshKeepsB()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auth/refresh", new { refreshToken = _userRefresh });
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        if (json.RootElement.GetProperty("activeOrganization")
                .GetProperty("id").GetString() != _orgBId.ToString())
        {
            throw new InvalidOperationException("Refresh reverted the active org.");
        }
    }

    [Then("the membership response is 403 with code {string}")]
    public void Then403WithCode(string code)
    {
        AssertStatus(_lastResponse!, HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(_lastBody);
        if (json.RootElement.GetProperty("code").GetString() != code)
        {
            throw new InvalidOperationException($"Expected code {code}.");
        }
    }

    [Then("a switch-denied audit row exists under Org A")]
    public async Task ThenSwitchDeniedAudited()
    {
        var response = await SendAsync(HttpMethod.Get,
            "/api/v1/audit-logs?action=organization.switch_denied", _userToken);
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(_lastBody);
        if (json.RootElement.GetProperty("total").GetInt32() != 1)
        {
            throw new InvalidOperationException(
                $"Expected one switch-denied audit row, got: {_lastBody}");
        }
    }

    [Then("no invitation is pending")]
    public async Task ThenNoInvitationPending()
    {
        var response = await SendAsync(HttpMethod.Get,
            "/api/v1/organizations/current/invitations", _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(_lastBody);
        if (json.RootElement.GetArrayLength() != 0)
        {
            throw new InvalidOperationException("An invitation was created.");
        }
    }

    [Then("they are a member with role Analyst")]
    public async Task ThenMemberWithAnalystRole()
    {
        AssertStatus(_lastResponse!, HttpStatusCode.OK);
        var response = await SendAsync(HttpMethod.Get,
            "/api/v1/organizations/current/members", _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(_lastBody);
        var member = json.RootElement.EnumerateArray().SingleOrDefault(
            m => m.GetProperty("email").GetString() == _inviteeEmail);
        if (member.ValueKind == JsonValueKind.Undefined
            || member.GetProperty("role").GetString() != "Analyst")
        {
            throw new InvalidOperationException(
                $"Invitee is not an Analyst member: {_lastBody}");
        }
    }

    [Then("the audit log records the invitation and acceptance")]
    public async Task ThenAuditRecordsInvitationAndAcceptance()
    {
        var response = await SendAsync(HttpMethod.Get,
            "/api/v1/audit-logs?pageSize=100", _ownerToken);
        AssertStatus(response, HttpStatusCode.OK);
        if (!_lastBody.Contains("invitation.created")
            || !_lastBody.Contains("invitation.accepted"))
        {
            throw new InvalidOperationException(
                $"Audit log missing invitation rows: {_lastBody}");
        }
    }

    private static string UniqueEmail() => $"spec-{Guid.NewGuid():N}@example.com";

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, string accessToken, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        _lastResponse = await _client.SendAsync(request);
        _lastBody = await _lastResponse.Content.ReadAsStringAsync();
        return _lastResponse;
    }

    private async Task<(string Email, string Token, string RefreshToken)>
        RegisterAndLoginAsync(string email)
    {
        await _client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = Password, displayName = "Spec User" });
        var login = await LoginAsync(email);
        return (email, login.Token, login.RefreshToken);
    }

    private async Task<(string Token, string RefreshToken)> LoginAsync(string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password });
        AssertStatus(response, HttpStatusCode.OK);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        return (
            json.RootElement.GetProperty("accessToken").GetString()!,
            json.RootElement.GetProperty("refreshToken").GetString()!);
    }

    private async Task<(string Email, string Token, string RefreshToken, Guid OrganizationId)>
        RegisterWithOrgAsync(string orgName)
    {
        var email = UniqueEmail();
        var (_, token, _) = await RegisterAndLoginAsync(email);
        var response = await SendAsync(HttpMethod.Post, "/api/v1/organizations",
            token, new { name = orgName, reportingCurrency = "INR" });
        AssertStatus(response, HttpStatusCode.Created);
        using var json = JsonDocument.Parse(_lastBody);
        return (
            email,
            json.RootElement.GetProperty("accessToken").GetString()!,
            json.RootElement.GetProperty("refreshToken").GetString()!,
            Guid.Parse(json.RootElement.GetProperty("organization")
                .GetProperty("id").GetString()!));
    }

    private async Task<string> InviteAsync(string ownerToken, string email, string role)
    {
        var response = await SendAsync(
            HttpMethod.Post, "/api/v1/organizations/current/invitations",
            ownerToken, new { email, role });
        AssertStatus(response, HttpStatusCode.Created);
        using var json = JsonDocument.Parse(_lastBody);
        return json.RootElement.GetProperty("acceptUrl")
            .GetString()!.Split('/')[2];
    }

    private void AssertStatus(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            throw new InvalidOperationException(
                $"Expected {expected}, got {response.StatusCode}: {_lastBody}");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
