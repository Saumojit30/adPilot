using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Application.Identity;

// T2 use cases (FR-1.1, FR-1.2). No HTTP, no EF: stores, hasher and
// token service are interfaces; Infrastructure implements them.

internal static class IdentityMapping
{
    public static string NormalizeEmail(string email) =>
        email.Trim().ToLowerInvariant();

    public static UserDto ToDto(AppUser user) =>
        new(user.Id, user.Email, user.DisplayName);

    public static MembershipDto ToDto(MembershipInfo membership) => new(
        membership.OrganizationId,
        membership.OrganizationName,
        membership.Role.ToString());

    public static ActiveOrganizationDto? ToActiveDto(MembershipInfo? active) =>
        active is null
            ? null
            : new ActiveOrganizationDto(
                active.OrganizationId, active.OrganizationName, active.Role.ToString());

    /// <summary>
    /// Active-organization rule (decision 3, design.md §4): earliest
    /// Organization.CreatedUtc, tie-break OrganizationId; null when the
    /// user has no memberships. Deterministic until T4 switching.
    /// </summary>
    public static MembershipInfo? SelectActiveOrganization(
        IReadOnlyList<MembershipInfo> memberships) =>
        memberships
            .OrderBy(m => m.OrganizationCreatedUtc)
            .ThenBy(m => m.OrganizationId)
            .FirstOrDefault();
}

/// <summary>Mints an access+refresh pair and persists the refresh hash.</summary>
internal sealed class SessionIssuer(
    ITokenService tokens, IRefreshTokenStore refreshTokens, TimeProvider clock)
{
    public async Task<(string AccessToken, string RefreshToken)> IssueAsync(
        AppUser user, MembershipInfo? active, CancellationToken ct)
    {
        var (plainText, hash) = tokens.GenerateRefreshToken();
        await refreshTokens.AddAsync(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = hash,
            ExpiresUtc = clock.GetUtcNow().UtcDateTime + tokens.RefreshTokenLifetime,
            // T4 decision 5: the chain records the active organization.
            OrganizationId = active?.OrganizationId,
        }, ct);
        return (tokens.MintAccessToken(user, active), plainText);
    }

    public AuthResponse ToAuthResponse(
        AppUser user,
        IReadOnlyList<MembershipInfo> memberships,
        MembershipInfo? active,
        (string AccessToken, string RefreshToken) pair) => new(
        pair.AccessToken,
        pair.RefreshToken,
        tokens.AccessTokenLifetimeSeconds,
        IdentityMapping.ToDto(user),
        IdentityMapping.ToActiveDto(active),
        memberships.Select(IdentityMapping.ToDto).ToList(),
        Permissions.ForRole(active?.Role));
}

public sealed class RegisterUser(IUserStore users, IPasswordHasher hasher, TimeProvider clock)
{
    public async Task<IdentityResult<RegisterResponse>> ExecuteAsync(
        RegisterRequest request, CancellationToken ct)
    {
        var email = IdentityMapping.NormalizeEmail(request.Email!);
        if (await users.FindByEmailAsync(email, ct) is not null)
        {
            return IdentityErrors.EmailTaken<RegisterResponse>();
        }

        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            Email = email,
            PasswordHash = hasher.Hash(request.Password!),
            DisplayName = request.DisplayName!.Trim(),
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
        };
        // Unique-index race between the check and the insert also lands here.
        if (!await users.AddAsync(user, ct))
        {
            return IdentityErrors.EmailTaken<RegisterResponse>();
        }

        return IdentityResult<RegisterResponse>.Success(
            new RegisterResponse(IdentityMapping.ToDto(user)), status: 201);
    }
}

public sealed class LoginUser(
    IUserStore users,
    IPasswordHasher hasher,
    IMembershipBootstrap memberships,
    ITokenService tokens,
    IRefreshTokenStore refreshTokens,
    IAuditWriter auditWriter,
    ITenantScope tenantScope,
    TimeProvider clock)
{
    public async Task<IdentityResult<AuthResponse>> ExecuteAsync(
        LoginRequest request, RequestAuditContext audit, CancellationToken ct)
    {
        var email = IdentityMapping.NormalizeEmail(request.Email!);
        var user = await users.FindByEmailAsync(email, ct);

        // Verify against a dummy hash when the account does not exist so
        // timing does not reveal account existence (design.md §2).
        var verification = hasher.Verify(
            user?.PasswordHash ?? hasher.DummyHash, request.Password!);
        if (user is null || verification == PasswordVerification.Failed)
        {
            return IdentityErrors.InvalidCredentials<AuthResponse>();
        }

        if (verification == PasswordVerification.SuccessRehashNeeded)
        {
            await users.UpdatePasswordHashAsync(
                user.Id, hasher.Hash(request.Password!), ct);
        }

        // ADR-009 bootstrap read: memberships under UserId context only,
        // after password verification.
        var userMemberships = await memberships.GetMembershipsForUserAsync(user.Id, ct);
        var active = IdentityMapping.SelectActiveOrganization(userMemberships);
        var issuer = new SessionIssuer(tokens, refreshTokens, clock);
        (string AccessToken, string RefreshToken) pair;
        if (active is not null)
        {
            // FR-1.6: login success audited under the active org, staged
            // into the same SaveChanges as the refresh-token insert
            // (decision 4). Scope begins before that write opens its
            // connection, so session context matches the audit row.
            // Failed logins have no tenant to audit under: structured
            // log only (design §6, flagged gap).
            using var scope = tenantScope.BeginOrganization(
                active.OrganizationId, user.Id, active.Role);
            auditWriter.Stage(AuditEntry.Create(
                active.OrganizationId, user.Id, AuditActions.LoginSucceeded,
                user.Id.ToString(), audit));
            pair = await issuer.IssueAsync(user, active, ct);
        }
        else
        {
            pair = await issuer.IssueAsync(user, active, ct);
        }
        return IdentityResult<AuthResponse>.Success(
            issuer.ToAuthResponse(user, userMemberships, active, pair));
    }
}

public sealed class RefreshSession(
    IUserStore users,
    IMembershipBootstrap memberships,
    ITokenService tokens,
    IRefreshTokenStore refreshTokens,
    TimeProvider clock)
{
    public async Task<IdentityResult<AuthResponse>> ExecuteAsync(
        RefreshRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var presented = await refreshTokens.FindByHashAsync(
            tokens.HashRefreshToken(request.RefreshToken!), ct);
        if (presented is null)
        {
            return IdentityErrors.InvalidRefreshToken<AuthResponse>();
        }

        // Reuse: an already-rotated token presented again. Revoke the
        // whole descended chain, including the current token (ADR-005).
        if (presented.ReplacedById is not null)
        {
            await refreshTokens.RevokeChainAsync(presented, now, ct);
            return IdentityErrors.RefreshReuseDetected<AuthResponse>();
        }

        // Revoked without a successor = logout revocation: plain 401,
        // not a chain-kill event (design.md §3).
        if (presented.RevokedUtc is not null || presented.ExpiresUtc <= now)
        {
            return IdentityErrors.InvalidRefreshToken<AuthResponse>();
        }

        var user = await users.FindByIdAsync(presented.UserId, ct);
        if (user is null)
        {
            return IdentityErrors.InvalidRefreshToken<AuthResponse>();
        }

        // T4 decision 5: the chain records the active organization;
        // refresh re-validates membership and mints claims with the
        // CURRENT role. Removed member: 401 and the chain is revoked.
        // Null-org chains (zero-membership login, pre-T4 legacy) refresh
        // to a no-org token. This replaces T2's earliest-org re-derivation.
        var userMemberships = await memberships.GetMembershipsForUserAsync(user.Id, ct);
        MembershipInfo? active = null;
        if (presented.OrganizationId is not null)
        {
            active = userMemberships.FirstOrDefault(
                m => m.OrganizationId == presented.OrganizationId.Value);
            if (active is null)
            {
                await refreshTokens.RevokeChainAsync(presented, now, ct);
                return IdentityErrors.InvalidRefreshToken<AuthResponse>();
            }
        }

        var (plainText, hash) = tokens.GenerateRefreshToken();
        var successor = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = hash,
            ExpiresUtc = now + tokens.RefreshTokenLifetime,
            OrganizationId = active?.OrganizationId,
        };
        if (!await refreshTokens.RotateAsync(presented, successor, now, ct))
        {
            // Lost a concurrent-refresh race: the token was rotated by
            // the winner, so this presentation is reuse by definition.
            var reloaded = await refreshTokens.FindByHashAsync(presented.TokenHash, ct);
            if (reloaded is not null)
            {
                await refreshTokens.RevokeChainAsync(reloaded, now, ct);
            }

            return IdentityErrors.RefreshReuseDetected<AuthResponse>();
        }

        var issuer = new SessionIssuer(tokens, refreshTokens, clock);
        return IdentityResult<AuthResponse>.Success(issuer.ToAuthResponse(
            user,
            userMemberships,
            active,
            (tokens.MintAccessToken(user, active), plainText)));
    }
}

public sealed class LogoutUser(ITokenService tokens, IRefreshTokenStore refreshTokens, TimeProvider clock)
{
    /// <summary>Idempotent: unknown or already-revoked tokens still succeed.</summary>
    public async Task ExecuteAsync(Guid callerUserId, LogoutRequest request, CancellationToken ct)
    {
        var presented = await refreshTokens.FindByHashAsync(
            tokens.HashRefreshToken(request.RefreshToken!), ct);
        // Only the owner can revoke; another user's token is left alone
        // and the response reveals nothing either way.
        if (presented is not null &&
            presented.UserId == callerUserId &&
            presented.RevokedUtc is null)
        {
            await refreshTokens.RevokeAsync(
                presented, clock.GetUtcNow().UtcDateTime, ct);
        }
    }
}

public sealed class CreateOrganization(
    IUserStore users,
    IMembershipBootstrap memberships,
    ITokenService tokens,
    IRefreshTokenStore refreshTokens,
    TimeProvider clock)
{
    public async Task<IdentityResult<CreateOrganizationResponse>> ExecuteAsync(
        Guid callerUserId, CreateOrganizationRequest request, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(callerUserId, ct);
        if (user is null)
        {
            return IdentityErrors.InvalidCredentials<CreateOrganizationResponse>();
        }

        var organization = new Organization
        {
            // Server-generated GUID: the bootstrap write sets the
            // OrganizationId session context to this value (ADR-009);
            // no tenant value ever comes from the request.
            Id = Guid.NewGuid(),
            Name = request.Name!.Trim(),
            ReportingCurrency = request.ReportingCurrency!.Trim().ToUpperInvariant(),
            Sensitivity = Enum.TryParse<Sensitivity>(
                request.Sensitivity, ignoreCase: true, out var sensitivity)
                ? sensitivity
                : Sensitivity.Medium,
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
        };
        await memberships.CreateOrganizationWithOwnerAsync(organization, user.Id, ct);

        var userMemberships = await memberships.GetMembershipsForUserAsync(user.Id, ct);
        var active = userMemberships.FirstOrDefault(
            m => m.OrganizationId == organization.Id)
            ?? new MembershipInfo(
                organization.Id, organization.Name, Role.Owner, organization.CreatedUtc);
        var issuer = new SessionIssuer(tokens, refreshTokens, clock);
        var pair = await issuer.IssueAsync(user, active, ct);
        return IdentityResult<CreateOrganizationResponse>.Success(
            new CreateOrganizationResponse(
                new OrganizationDto(
                    organization.Id,
                    organization.Name,
                    organization.ReportingCurrency,
                    organization.Sensitivity.ToString()),
                pair.AccessToken,
                pair.RefreshToken,
                tokens.AccessTokenLifetimeSeconds,
                IdentityMapping.ToDto(user),
                IdentityMapping.ToActiveDto(active)!,
                userMemberships.Select(IdentityMapping.ToDto).ToList(),
                Permissions.ForRole(active.Role)),
            status: 201);
    }
}

public sealed class GetMe(IUserStore users, IMembershipBootstrap memberships)
{
    public async Task<IdentityResult<MeResponse>> ExecuteAsync(
        Guid callerUserId, Guid? tokenOrganizationId, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(callerUserId, ct);
        if (user is null)
        {
            return IdentityErrors.InvalidCredentials<MeResponse>();
        }

        var userMemberships = await memberships.GetMembershipsForUserAsync(user.Id, ct);
        // Active org comes from the token claim, cross-checked against
        // actual membership (design.md §1); a stale claim yields null.
        var active = tokenOrganizationId is null
            ? null
            : userMemberships.FirstOrDefault(
                m => m.OrganizationId == tokenOrganizationId.Value);
        return IdentityResult<MeResponse>.Success(new MeResponse(
            IdentityMapping.ToDto(user),
            IdentityMapping.ToActiveDto(active),
            userMemberships.Select(IdentityMapping.ToDto).ToList(),
            Permissions.ForRole(active?.Role)));
    }
}
