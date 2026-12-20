using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using AdPilot.UnitTests.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AdPilot.UnitTests.MembershipAccess;

/// <summary>
/// T4 acceptance over HTTP against the SQLite substitute DB (proves
/// endpoint/use-case logic, NOT RLS — see SqliteSubstituteApiFactory;
/// RLS accept/audit/index/race behaviour is CI-only Testcontainers).
/// </summary>
public sealed class MembershipAccessApiTests
    : IClassFixture<SqliteSubstituteApiFactory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public MembershipAccessApiTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string UniqueEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private sealed record Session(
        string Email, string AccessToken, string RefreshToken, Guid? OrganizationId);

    private async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

    private HttpRequestMessage Authorized(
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

    private async Task<Session> RegisterAndLoginAsync(string email)
    {
        var register = await _client.PostAsJsonAsync(
            "/api/v1/auth/register",
            new { email, password = Password, displayName = "Test User" }, Ct);
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        return await LoginAsync(email);
    }

    private async Task<Session> LoginAsync(string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auth/login", new { email, password = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        var active = json.RootElement.GetProperty("activeOrganization");
        return new Session(
            email,
            json.RootElement.GetProperty("accessToken").GetString()!,
            json.RootElement.GetProperty("refreshToken").GetString()!,
            active.ValueKind == JsonValueKind.Null
                ? null
                : Guid.Parse(active.GetProperty("id").GetString()!));
    }

    private async Task<Session> CreateOrganizationAsync(Session session, string name)
    {
        var response = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/organizations", session.AccessToken,
                new { name, reportingCurrency = "INR" }), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        return session with
        {
            AccessToken = json.RootElement.GetProperty("accessToken").GetString()!,
            RefreshToken = json.RootElement.GetProperty("refreshToken").GetString()!,
            OrganizationId = Guid.Parse(
                json.RootElement.GetProperty("organization")
                    .GetProperty("id").GetString()!),
        };
    }

    private async Task<(HttpResponseMessage Response, string? AcceptToken)>
        InviteAsync(Session inviter, string email, string role)
    {
        var response = await _client.SendAsync(
            Authorized(HttpMethod.Post,
                "/api/v1/organizations/current/invitations", inviter.AccessToken,
                new { email, role }), Ct);
        string? token = null;
        if (response.StatusCode == HttpStatusCode.Created)
        {
            using var json = await ReadJsonAsync(response);
            var acceptUrl = json.RootElement.GetProperty("acceptUrl").GetString()!;
            token = acceptUrl.Split('/')[2];
            // Re-wrap: body already consumed by ReadJsonAsync is fine for
            // status assertions; callers needing the body re-invite.
        }

        return (response, token);
    }

    private async Task<HttpResponseMessage> AcceptAsync(Session session, string token) =>
        await _client.SendAsync(
            Authorized(HttpMethod.Post,
                $"/api/v1/invitations/{token}/accept", session.AccessToken), Ct);

    /// <summary>Owner + org, with a second user joined at the given role.</summary>
    private async Task<(Session Owner, Session Member)> OrgWithMemberAsync(string role)
    {
        var owner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Acme");
        var memberEmail = UniqueEmail();
        var (invite, token) = await InviteAsync(owner, memberEmail, role);
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
        var member = await RegisterAndLoginAsync(memberEmail);
        var accept = await AcceptAsync(member, token!);
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        using var json = await ReadJsonAsync(accept);
        member = member with
        {
            AccessToken = json.RootElement.GetProperty("accessToken").GetString()!,
            RefreshToken = json.RootElement.GetProperty("refreshToken").GetString()!,
            OrganizationId = owner.OrganizationId,
        };
        return (owner, member);
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string accessToken)
    {
        var response = await _client.SendAsync(
            Authorized(HttpMethod.Get, url, accessToken), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static (string? OrgId, string? Role) DecodeClaims(string jwt)
    {
        var payload = Encoding.UTF8.GetString(
            Base64UrlEncoder.DecodeBytes(jwt.Split('.')[1]));
        using var json = JsonDocument.Parse(payload);
        return (
            json.RootElement.TryGetProperty("org_id", out var org)
                ? org.GetString() : null,
            json.RootElement.TryGetProperty("role", out var role)
                ? role.GetString() : null);
    }

    private void WithDb(Guid organizationId, Action<AdPilotDbContext> action)
    {
        using var scope = _factory.Services.CreateScope();
        var tenantScope = scope.ServiceProvider.GetRequiredService<ITenantScope>();
        using var tenant = tenantScope.BeginOrganization(organizationId);
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        action(db);
    }

    [Fact]
    public async Task Invite_and_accept_joins_with_role_and_scoped_tokens()
    {
        var (owner, member) = await OrgWithMemberAsync("Analyst");
        var (orgId, role) = DecodeClaims(member.AccessToken);
        Assert.Equal(owner.OrganizationId.ToString(), orgId);
        Assert.Equal("Analyst", role);

        using var members = await GetJsonAsync(
            "/api/v1/organizations/current/members", owner.AccessToken);
        Assert.Equal(2, members.RootElement.GetArrayLength());

        using var current = await GetJsonAsync(
            "/api/v1/organizations/current", member.AccessToken);
        Assert.Equal(owner.OrganizationId.ToString(),
            current.RootElement.GetProperty("id").GetString());

        using var audit = await GetJsonAsync(
            "/api/v1/audit-logs?pageSize=100", owner.AccessToken);
        var actions = audit.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("action").GetString()).ToList();
        Assert.Contains("invitation.created", actions);
        Assert.Contains("invitation.accepted", actions);
    }

    [Fact]
    public async Task Admin_cannot_invite_owner_but_owner_can()
    {
        var (owner, admin) = await OrgWithMemberAsync("Admin");
        var (forbidden, _) = await InviteAsync(admin, UniqueEmail(), "Owner");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var json = await ReadJsonAsync(forbidden);
        Assert.Equal("auth.forbidden", json.RootElement.GetProperty("code").GetString());

        var (allowed, _) = await InviteAsync(admin, UniqueEmail(), "Admin");
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        var (ownerInvite, _) = await InviteAsync(owner, UniqueEmail(), "Owner");
        Assert.Equal(HttpStatusCode.Created, ownerInvite.StatusCode);
    }

    [Fact]
    public async Task Viewer_cannot_invite_or_read_members_or_audit()
    {
        var (_, viewer) = await OrgWithMemberAsync("Viewer");
        var (invite, _) = await InviteAsync(viewer, UniqueEmail(), "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, invite.StatusCode);

        foreach (var url in new[]
                 {
                     "/api/v1/organizations/current/members",
                     "/api/v1/audit-logs",
                     "/api/v1/organizations/current/invitations",
                 })
        {
            var response = await _client.SendAsync(
                Authorized(HttpMethod.Get, url, viewer.AccessToken), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        // Viewer can read the current organization.
        var current = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/organizations/current",
                viewer.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task Invite_existing_member_and_duplicate_pending_are_409()
    {
        var (owner, member) = await OrgWithMemberAsync("Viewer");
        var (alreadyMember, _) = await InviteAsync(owner, member.Email, "Admin");
        Assert.Equal(HttpStatusCode.Conflict, alreadyMember.StatusCode);
        using var json = await ReadJsonAsync(alreadyMember);
        Assert.Equal("invitation.already_member",
            json.RootElement.GetProperty("code").GetString());

        var email = UniqueEmail();
        var (first, _) = await InviteAsync(owner, email, "Viewer");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var (second, _) = await InviteAsync(owner, email, "Viewer");
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        using var json2 = await ReadJsonAsync(second);
        Assert.Equal("invitation.already_pending",
            json2.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Resend_rotates_token_and_revoke_kills_it()
    {
        var owner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Acme");
        var email = UniqueEmail();
        var (invite, oldToken) = await InviteAsync(owner, email, "Viewer");
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);

        using var list = await GetJsonAsync(
            "/api/v1/organizations/current/invitations", owner.AccessToken);
        var invitationId = list.RootElement[0].GetProperty("id").GetString();

        var resend = await _client.SendAsync(
            Authorized(HttpMethod.Post,
                $"/api/v1/organizations/current/invitations/{invitationId}/resend",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
        using var resendJson = await ReadJsonAsync(resend);
        var newToken = resendJson.RootElement.GetProperty("acceptUrl")
            .GetString()!.Split('/')[2];
        Assert.NotEqual(oldToken, newToken);

        var invitee = await RegisterAndLoginAsync(email);
        var oldAccept = await AcceptAsync(invitee, oldToken!);
        Assert.Equal(HttpStatusCode.NotFound, oldAccept.StatusCode);

        var revoke = await _client.SendAsync(
            Authorized(HttpMethod.Delete,
                $"/api/v1/organizations/current/invitations/{invitationId}",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        var revokedAccept = await AcceptAsync(invitee, newToken);
        Assert.Equal(HttpStatusCode.NotFound, revokedAccept.StatusCode);
        using var json = await ReadJsonAsync(revokedAccept);
        Assert.Equal("invitation.not_found",
            json.RootElement.GetProperty("code").GetString());

        using var empty = await GetJsonAsync(
            "/api/v1/organizations/current/invitations", owner.AccessToken);
        Assert.Equal(0, empty.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Wrong_email_accept_is_403_unconsumed_and_audited()
    {
        var owner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Acme");
        var email = UniqueEmail();
        var (_, token) = await InviteAsync(owner, email, "Analyst");

        var wrong = await RegisterAndLoginAsync(UniqueEmail());
        var denied = await AcceptAsync(wrong, token!);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var json = await ReadJsonAsync(denied);
        Assert.Equal("invitation.email_mismatch",
            json.RootElement.GetProperty("code").GetString());

        // Token unconsumed: the right person can still accept.
        var right = await RegisterAndLoginAsync(email);
        var accepted = await AcceptAsync(right, token!);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        using var audit = await GetJsonAsync(
            "/api/v1/audit-logs?action=invitation.accept_denied", owner.AccessToken);
        Assert.Equal(1, audit.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Accepted_token_reuse_is_409_and_expired_is_410()
    {
        var (owner, member) = await OrgWithMemberAsync("Viewer");
        // Reuse: invite a second person, accept, present again.
        var email = UniqueEmail();
        var (_, token) = await InviteAsync(owner, email, "Viewer");
        var invitee = await RegisterAndLoginAsync(email);
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(invitee, token!)).StatusCode);
        var reuse = await AcceptAsync(invitee, token!);
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);
        using var json = await ReadJsonAsync(reuse);
        Assert.Equal("invitation.already_accepted",
            json.RootElement.GetProperty("code").GetString());
        _ = member;

        // Expired: backdate the invitation in the substitute DB.
        var email2 = UniqueEmail();
        var (_, token2) = await InviteAsync(owner, email2, "Viewer");
        WithDb(owner.OrganizationId!.Value, db =>
        {
            var invitation = db.Invitations.Single(i => i.Email == email2);
            invitation.ExpiresUtc = DateTime.UtcNow.AddDays(-1);
            db.SaveChanges();
        });
        var invitee2 = await RegisterAndLoginAsync(email2);
        var expired = await AcceptAsync(invitee2, token2!);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
        using var json2 = await ReadJsonAsync(expired);
        Assert.Equal("invitation.expired",
            json2.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Raw_invitation_token_is_never_stored()
    {
        var owner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Acme");
        var email = UniqueEmail();
        var (_, token) = await InviteAsync(owner, email, "Viewer");
        WithDb(owner.OrganizationId!.Value, db =>
        {
            var invitation = db.Invitations.Single(i => i.Email == email);
            Assert.NotEqual(token, invitation.TokenHash);
            Assert.Equal(64, invitation.TokenHash.Length);
            var index = db.InvitationTokenIndexes.Single(
                i => i.InvitationId == invitation.Id);
            Assert.Equal(invitation.TokenHash, index.TokenHash);
        });
    }

    [Fact]
    public async Task Switch_shows_only_target_org_and_refresh_preserves_it()
    {
        // User owns Org A (created first: earliest-org login lands
        // there) and is Analyst in Org B.
        var user = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Org A");
        var orgBOwner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Org B");
        var (_, token) = await InviteAsync(orgBOwner, user.Email, "Analyst");
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(user, token!)).StatusCode);

        var login = await LoginAsync(user.Email);
        // Earliest org (A) is active at login; switch to B.
        Assert.Equal(user.OrganizationId, login.OrganizationId);
        var switched = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/auth/switch-organization",
                login.AccessToken,
                new
                {
                    organizationId = orgBOwner.OrganizationId,
                    refreshToken = login.RefreshToken,
                }), Ct);
        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
        using var json = await ReadJsonAsync(switched);
        var access = json.RootElement.GetProperty("accessToken").GetString()!;
        var refresh = json.RootElement.GetProperty("refreshToken").GetString()!;
        var (orgId, role) = DecodeClaims(access);
        Assert.Equal(orgBOwner.OrganizationId.ToString(), orgId);
        Assert.Equal("Analyst", role);

        using var current = await GetJsonAsync(
            "/api/v1/organizations/current", access);
        Assert.Equal("Org B", current.RootElement.GetProperty("name").GetString());

        // Refresh preserves B (does not revert to earliest Org A).
        var refreshed = await _client.PostAsJsonAsync(
            "/api/v1/auth/refresh", new { refreshToken = refresh }, Ct);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        using var refreshedJson = await ReadJsonAsync(refreshed);
        Assert.Equal(orgBOwner.OrganizationId.ToString(),
            refreshedJson.RootElement.GetProperty("activeOrganization")
                .GetProperty("id").GetString());
        Assert.Equal("Analyst",
            refreshedJson.RootElement.GetProperty("activeOrganization")
                .GetProperty("role").GetString());
    }

    [Fact]
    public async Task Switch_to_non_member_org_is_403_and_audited_under_caller_org()
    {
        var user = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Org A");
        var otherOwner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Org B");

        var denied = await _client.SendAsync(
            Authorized(HttpMethod.Post, "/api/v1/auth/switch-organization",
                user.AccessToken,
                new
                {
                    organizationId = otherOwner.OrganizationId,
                    refreshToken = user.RefreshToken,
                }), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var json = await ReadJsonAsync(denied);
        Assert.Equal("tenant.forbidden",
            json.RootElement.GetProperty("code").GetString());

        using var auditA = await GetJsonAsync(
            "/api/v1/audit-logs?action=organization.switch_denied",
            user.AccessToken);
        Assert.Equal(1, auditA.RootElement.GetProperty("total").GetInt32());

        // Never written into the victim tenant's audit log.
        using var auditB = await GetJsonAsync(
            "/api/v1/audit-logs?action=organization.switch_denied",
            otherOwner.AccessToken);
        Assert.Equal(0, auditB.RootElement.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Last_owner_cannot_be_demoted_or_removed()
    {
        var (owner, _) = await OrgWithMemberAsync("Admin");
        using var members = await GetJsonAsync(
            "/api/v1/organizations/current/members", owner.AccessToken);
        var ownerId = members.RootElement.EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "Owner")
            .GetProperty("userId").GetString();

        var demote = await _client.SendAsync(
            Authorized(HttpMethod.Patch,
                $"/api/v1/organizations/current/members/{ownerId}",
                owner.AccessToken, new { role = "Admin" }), Ct);
        Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);
        using var json = await ReadJsonAsync(demote);
        Assert.Equal("membership.last_owner",
            json.RootElement.GetProperty("code").GetString());

        var remove = await _client.SendAsync(
            Authorized(HttpMethod.Delete,
                $"/api/v1/organizations/current/members/{ownerId}",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.Conflict, remove.StatusCode);
    }

    [Fact]
    public async Task Role_change_and_removal_apply_at_refresh()
    {
        var (owner, admin) = await OrgWithMemberAsync("Admin");
        using var members = await GetJsonAsync(
            "/api/v1/organizations/current/members", owner.AccessToken);
        var adminId = members.RootElement.EnumerateArray()
            .Single(m => m.GetProperty("email").GetString() == admin.Email)
            .GetProperty("userId").GetString();

        var demote = await _client.SendAsync(
            Authorized(HttpMethod.Patch,
                $"/api/v1/organizations/current/members/{adminId}",
                owner.AccessToken, new { role = "Viewer" }), Ct);
        Assert.Equal(HttpStatusCode.OK, demote.StatusCode);

        var refreshed = await _client.PostAsJsonAsync(
            "/api/v1/auth/refresh", new { refreshToken = admin.RefreshToken }, Ct);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        using var refreshedJson = await ReadJsonAsync(refreshed);
        Assert.Equal("Viewer",
            refreshedJson.RootElement.GetProperty("activeOrganization")
                .GetProperty("role").GetString());
        var newRefresh = refreshedJson.RootElement
            .GetProperty("refreshToken").GetString()!;

        var remove = await _client.SendAsync(
            Authorized(HttpMethod.Delete,
                $"/api/v1/organizations/current/members/{adminId}",
                owner.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);

        // Removed member cannot refresh back in; chain revoked.
        var afterRemoval = await _client.PostAsJsonAsync(
            "/api/v1/auth/refresh", new { refreshToken = newRefresh }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRemoval.StatusCode);
    }

    [Fact]
    public async Task Cross_tenant_member_id_is_identical_404()
    {
        var (owner, _) = await OrgWithMemberAsync("Viewer");
        var (outsiderOwner, outsider) = await OrgWithMemberAsync("Viewer");
        using var outsiderMembers = await GetJsonAsync(
            "/api/v1/organizations/current/members",
            outsiderOwner.AccessToken);
        var outsiderId = outsiderMembers.RootElement.EnumerateArray()
            .Single(m => m.GetProperty("email").GetString() == outsider.Email)
            .GetProperty("userId").GetString();

        async Task<(HttpStatusCode, string, string)> PatchAsync(string userId)
        {
            var response = await _client.SendAsync(
                Authorized(HttpMethod.Patch,
                    $"/api/v1/organizations/current/members/{userId}",
                    owner.AccessToken, new { role = "Admin" }), Ct);
            using var json = await ReadJsonAsync(response);
            return (response.StatusCode,
                json.RootElement.GetProperty("code").GetString()!,
                json.RootElement.GetProperty("detail").GetString()!);
        }

        var crossTenant = await PatchAsync(outsiderId!);
        var nonexistent = await PatchAsync(Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.Item1);
        Assert.Equal(crossTenant, nonexistent);
    }

    [Fact]
    public async Task Members_list_is_scoped_to_current_org_only()
    {
        // Caller belongs to two orgs; list under A shows only A members
        // even though the Membership dual filter unions own rows.
        var user = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Org A");
        var orgBOwner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Org B");
        var (_, token) = await InviteAsync(orgBOwner, user.Email, "Admin");
        Assert.Equal(HttpStatusCode.OK, (await AcceptAsync(user, token!)).StatusCode);
        var (_, token2) = await InviteAsync(user, UniqueEmail(), "Viewer");
        _ = token2;

        var login = await LoginAsync(user.Email); // active = Org A (earliest)
        using var members = await GetJsonAsync(
            "/api/v1/organizations/current/members", login.AccessToken);
        var emails = members.RootElement.EnumerateArray()
            .Select(m => m.GetProperty("email").GetString()).ToList();
        Assert.Equal([user.Email], emails);
    }

    [Fact]
    public async Task Audit_log_is_tenant_scoped_filtered_and_paginated()
    {
        var (owner, _) = await OrgWithMemberAsync("Admin");
        var otherOwner = await CreateOrganizationAsync(
            await RegisterAndLoginAsync(UniqueEmail()), "Other");
        _ = otherOwner;

        using var page = await GetJsonAsync(
            "/api/v1/audit-logs?page=1&pageSize=2", owner.AccessToken);
        Assert.Equal(2, page.RootElement.GetProperty("items").GetArrayLength());
        Assert.True(page.RootElement.GetProperty("total").GetInt32() >= 2);
        Assert.Equal(1, page.RootElement.GetProperty("page").GetInt32());

        using var filtered = await GetJsonAsync(
            "/api/v1/audit-logs?action=member.role_changed", owner.AccessToken);
        Assert.Equal(0, filtered.RootElement.GetProperty("total").GetInt32());

        // Login success audited exactly once per login under active org.
        var before = await AuditTotalAsync(owner.AccessToken, "auth.login_succeeded");
        _ = await LoginAsync(owner.Email);
        var after = await AuditTotalAsync(owner.AccessToken, "auth.login_succeeded");
        Assert.Equal(before + 1, after);
    }

    private async Task<int> AuditTotalAsync(string accessToken, string action)
    {
        using var json = await GetJsonAsync(
            $"/api/v1/audit-logs?action={action}", accessToken);
        return json.RootElement.GetProperty("total").GetInt32();
    }

    [Fact]
    public async Task No_org_token_gets_403_tenant_forbidden_on_tenant_endpoints()
    {
        var session = await RegisterAndLoginAsync(UniqueEmail());
        var response = await _client.SendAsync(
            Authorized(HttpMethod.Get, "/api/v1/organizations/current",
                session.AccessToken), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal("tenant.forbidden",
            json.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Accept_when_already_member_is_409()
    {
        var (owner, member) = await OrgWithMemberAsync("Viewer");
        // Construct the race the create-check normally prevents: a pending
        // invitation for someone who is already a member.
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        WithDb(owner.OrganizationId!.Value, db =>
        {
            var invitation = new Invitation
            {
                Id = Guid.NewGuid(),
                OrganizationId = owner.OrganizationId.Value,
                Email = member.Email,
                Role = Role.Admin,
                TokenHash = hash,
                ExpiresUtc = DateTime.UtcNow.AddDays(7),
            };
            db.Invitations.Add(invitation);
            db.InvitationTokenIndexes.Add(new InvitationTokenIndex
            {
                TokenHash = hash,
                InvitationId = invitation.Id,
                OrganizationId = owner.OrganizationId.Value,
                ExpiresUtc = invitation.ExpiresUtc,
            });
            db.SaveChanges();
        });

        var response = await AcceptAsync(member, token);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal("invitation.already_member",
            json.RootElement.GetProperty("code").GetString());
    }
}

/// <summary>
/// Audit-failure fault injection (decision 4): a writer that throws on
/// member.role_changed must roll the role change back.
/// </summary>
public sealed class AuditFailureApiTests : IClassFixture<AuditFailureApiTests.Factory>
{
    private const string Password = "Str0ng!passw0rd";
    private readonly Factory _factory;
    private readonly HttpClient _client;

    public sealed class Factory : SqliteSubstituteApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                foreach (var descriptor in services
                             .Where(d => d.ServiceType == typeof(IAuditWriter))
                             .ToList())
                {
                    services.Remove(descriptor);
                }

                services.AddScoped<IAuditWriter>(sp => new ThrowingAuditWriter(
                    new EfAuditWriter(
                        sp.GetRequiredService<AdPilotDbContext>(),
                        TimeProvider.System)));
            });
        }
    }

    private sealed class ThrowingAuditWriter(IAuditWriter inner) : IAuditWriter
    {
        public object Stage(AuditEntry entry) =>
            entry.Action == AuditActions.MemberRoleChanged
                ? throw new InvalidOperationException("audit store unavailable")
                : inner.Stage(entry);

        public void Unstage(object staged) => inner.Unstage(staged);

        public Task WriteAsync(AuditEntry entry, CancellationToken ct) =>
            inner.WriteAsync(entry, ct);
    }

    public AuditFailureApiTests(Factory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Audit_failure_rolls_back_role_change()
    {
        var ct = TestContext.Current.CancellationToken;
        var ownerEmail = $"owner-{Guid.NewGuid():N}@example.com";
        var memberEmail = $"member-{Guid.NewGuid():N}@example.com";

        async Task<JsonDocument> PostAsync(
            string url, object body, string? accessToken = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(body),
            };
            if (accessToken is not null)
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", accessToken);
            }

            var response = await _client.SendAsync(request, ct);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }

        _ = await PostAsync("/api/v1/auth/register",
            new { email = ownerEmail, password = Password, displayName = "Owner" });
        using var ownerLogin = await PostAsync("/api/v1/auth/login",
            new { email = ownerEmail, password = Password });
        var ownerToken = ownerLogin.RootElement.GetProperty("accessToken").GetString()!;
        using var org = await PostAsync("/api/v1/organizations",
            new { name = "Acme", reportingCurrency = "INR" }, ownerToken);
        ownerToken = org.RootElement.GetProperty("accessToken").GetString()!;

        using var invite = await PostAsync(
            "/api/v1/organizations/current/invitations",
            new { email = memberEmail, role = "Viewer" }, ownerToken);
        var token = invite.RootElement.GetProperty("acceptUrl")
            .GetString()!.Split('/')[2];

        _ = await PostAsync("/api/v1/auth/register",
            new { email = memberEmail, password = Password, displayName = "Member" });
        using var memberLogin = await PostAsync("/api/v1/auth/login",
            new { email = memberEmail, password = Password });
        var memberToken = memberLogin.RootElement.GetProperty("accessToken").GetString()!;
        var acceptRequest = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/invitations/{token}/accept");
        acceptRequest.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", memberToken);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.SendAsync(acceptRequest, ct)).StatusCode);

        var membersRequest = new HttpRequestMessage(
            HttpMethod.Get, "/api/v1/organizations/current/members");
        membersRequest.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", ownerToken);
        var membersResponse = await _client.SendAsync(membersRequest, ct);
        using var members = JsonDocument.Parse(
            await membersResponse.Content.ReadAsStringAsync(ct));
        var memberId = members.RootElement.EnumerateArray()
            .Single(m => m.GetProperty("email").GetString() == memberEmail)
            .GetProperty("userId").GetString();

        var patch = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/api/v1/organizations/current/members/{memberId}")
        {
            Content = JsonContent.Create(new { role = "Admin" }),
        };
        patch.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", ownerToken);
        var patchResponse = await _client.SendAsync(patch, ct);
        Assert.Equal(HttpStatusCode.InternalServerError, patchResponse.StatusCode);

        // Role unchanged: the audit failure rolled the mutation back.
        var verifyRequest = new HttpRequestMessage(
            HttpMethod.Get, "/api/v1/organizations/current/members");
        verifyRequest.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", ownerToken);
        var verifyResponse = await _client.SendAsync(verifyRequest, ct);
        using var verify = JsonDocument.Parse(
            await verifyResponse.Content.ReadAsStringAsync(ct));
        var role = verify.RootElement.EnumerateArray()
            .Single(m => m.GetProperty("email").GetString() == memberEmail)
            .GetProperty("role").GetString();
        Assert.Equal("Viewer", role);
    }
}
