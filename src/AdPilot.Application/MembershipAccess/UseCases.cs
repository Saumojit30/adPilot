using AdPilot.Application.Identity;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Application.MembershipAccess;

// T4 use cases (FR-1.3–FR-1.6). Controllers declare permissions; role
// ceilings and lifecycle rules live here, tested, never in attributes.
// Audit entries are staged inside the same transaction as each security
// mutation (decision 4, fail-closed).

internal static class MembershipAccessErrors
{
    public static IdentityResult<T> Forbidden<T>() =>
        IdentityResult<T>.Failure(
            403, "auth.forbidden",
            "The caller does not have permission for this operation.");

    public static IdentityResult<T> InvitationNotFound<T>() =>
        IdentityResult<T>.Failure(
            404, "invitation.not_found", "Invitation not found.");

    public static IdentityResult<T> MemberNotFound<T>() =>
        IdentityResult<T>.Failure(
            404, "resource.not_found", "Member not found.");
}

internal static class RoleParsing
{
    public static bool TryParse(string? value, out Role role) =>
        Enum.TryParse(value, ignoreCase: true, out role)
        && Enum.IsDefined(role);
}

public sealed class CreateInvitation(
    ITenantContext tenant,
    IMembershipAccessStore store,
    ITokenService tokens,
    IInvitationDelivery delivery,
    TimeProvider clock)
{
    /// <summary>Invitation lifetime (design §3; docs don't specify).</summary>
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    public async Task<IdentityResult<InvitationDto>> ExecuteAsync(
        CreateInvitationRequest request, RequestAuditContext audit, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var email = IdentityMapping.NormalizeEmail(request.Email!);
        RoleParsing.TryParse(request.Role, out var role);

        // Ceiling (decision 2): Admin invites up to Admin; only an Owner
        // may invite an Owner. Permission policy already gated Admin+.
        if (role == Role.Owner && tenant.Role != Role.Owner)
        {
            return MembershipAccessErrors.Forbidden<InvitationDto>();
        }

        if (await store.IsMemberByEmailAsync(organizationId, email, ct))
        {
            return IdentityResult<InvitationDto>.Failure(
                409, "invitation.already_member",
                "That email already belongs to a member of this organization.");
        }

        if (await store.PendingInvitationExistsAsync(organizationId, email, ct))
        {
            return IdentityResult<InvitationDto>.Failure(
                409, "invitation.already_pending",
                "A pending invitation already exists for that email; resend it instead.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var (plainText, hash) = tokens.GenerateOpaqueToken();
        var invitation = new Invitation
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            Email = email,
            Role = role,
            TokenHash = hash,
            ExpiresUtc = now + InvitationLifetime,
            InvitedByUserId = tenant.UserId,
        };
        var index = new InvitationTokenIndex
        {
            TokenHash = hash,
            InvitationId = invitation.Id,
            OrganizationId = organizationId,
            ExpiresUtc = invitation.ExpiresUtc,
        };
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.InvitationCreated,
            invitation.Id.ToString(), audit,
            ("email", email), ("role", role.ToString()));
        if (!await store.CreateInvitationAsync(invitation, index, auditEntry, ct))
        {
            // Filtered unique index lost the race against a concurrent invite.
            return IdentityResult<InvitationDto>.Failure(
                409, "invitation.already_pending",
                "A pending invitation already exists for that email; resend it instead.");
        }

        // Raw token leaves exactly once, through the delivery seam
        // (decision 1); it is never stored or logged.
        var acceptUrl = await delivery.DeliverAsync(
            new InvitationDeliveryMessage(
                invitation.Id, organizationId, email, role,
                plainText, invitation.ExpiresUtc),
            ct);
        return IdentityResult<InvitationDto>.Success(
            new InvitationDto(
                invitation.Id, email, role.ToString(),
                invitation.ExpiresUtc, acceptUrl),
            status: 201);
    }
}

public sealed class ListInvitations(ITenantContext tenant, IMembershipAccessStore store)
{
    public async Task<IReadOnlyList<InvitationListItemDto>> ExecuteAsync(
        CancellationToken ct)
    {
        var invitations = await store.ListPendingInvitationsAsync(
            tenant.RequireOrganizationId(), ct);
        return invitations
            .Select(i => new InvitationListItemDto(
                i.Id, i.Email, i.Role.ToString(), i.ExpiresUtc, i.InvitedByUserId))
            .ToList();
    }
}

public sealed class ResendInvitation(
    ITenantContext tenant,
    IMembershipAccessStore store,
    ITokenService tokens,
    IInvitationDelivery delivery,
    TimeProvider clock)
{
    public async Task<IdentityResult<InvitationDto>> ExecuteAsync(
        Guid invitationId, RequestAuditContext audit, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var (plainText, hash) = tokens.GenerateOpaqueToken();
        var expiresUtc = clock.GetUtcNow().UtcDateTime
                         + CreateInvitation.InvitationLifetime;
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.InvitationResent,
            invitationId.ToString(), audit);
        var (outcome, invitation) = await store.ResendInvitationAsync(
            organizationId, invitationId, hash, expiresUtc, auditEntry, ct);
        if (outcome != InvitationMutationOutcome.Done || invitation is null)
        {
            return MapOutcome<InvitationDto>(outcome);
        }

        // Token rotation: the previous link is dead from this moment.
        var acceptUrl = await delivery.DeliverAsync(
            new InvitationDeliveryMessage(
                invitation.Id, organizationId, invitation.Email,
                invitation.Role, plainText, expiresUtc),
            ct);
        return IdentityResult<InvitationDto>.Success(new InvitationDto(
            invitation.Id, invitation.Email, invitation.Role.ToString(),
            expiresUtc, acceptUrl));
    }

    internal static IdentityResult<T> MapOutcome<T>(InvitationMutationOutcome outcome) =>
        outcome switch
        {
            InvitationMutationOutcome.AlreadyAccepted =>
                IdentityResult<T>.Failure(
                    409, "invitation.already_accepted",
                    "This invitation has already been accepted."),
            InvitationMutationOutcome.AlreadyRevoked =>
                IdentityResult<T>.Failure(
                    409, "invitation.already_revoked",
                    "This invitation has already been revoked."),
            _ => MembershipAccessErrors.InvitationNotFound<T>(),
        };
}

public sealed class RevokeInvitation(
    ITenantContext tenant, IMembershipAccessStore store, TimeProvider clock)
{
    public async Task<IdentityResult<InvitationListItemDto>> ExecuteAsync(
        Guid invitationId, RequestAuditContext audit, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.InvitationRevoked,
            invitationId.ToString(), audit);
        var (outcome, invitation) = await store.RevokeInvitationAsync(
            organizationId, invitationId,
            clock.GetUtcNow().UtcDateTime, auditEntry, ct);
        if (outcome != InvitationMutationOutcome.Done || invitation is null)
        {
            return ResendInvitation.MapOutcome<InvitationListItemDto>(outcome);
        }

        return IdentityResult<InvitationListItemDto>.Success(
            new InvitationListItemDto(
                invitation.Id, invitation.Email, invitation.Role.ToString(),
                invitation.ExpiresUtc, invitation.InvitedByUserId));
    }
}

public sealed class AcceptInvitation(
    ITenantContext tenant,
    IUserStore users,
    IMembershipBootstrap bootstrap,
    ITokenService tokens,
    IRefreshTokenStore refreshTokens,
    TimeProvider clock)
{
    public async Task<IdentityResult<AuthResponse>> ExecuteAsync(
        string plainTextToken, RequestAuditContext audit, CancellationToken ct)
    {
        var caller = await users.FindByIdAsync(tenant.UserId!.Value, ct);
        if (caller is null)
        {
            return IdentityErrors.InvalidCredentials<AuthResponse>();
        }

        var tokenHash = tokens.HashOpaqueToken(plainTextToken);
        var info = await bootstrap.FindInvitationByTokenHashAsync(tokenHash, ct);
        if (info is null)
        {
            // Unknown and revoked-and-purged are indistinguishable.
            return MembershipAccessErrors.InvitationNotFound<AuthResponse>();
        }

        // The bootstrap re-validates inside the accept transaction under
        // server-set org context (ADR-009 ordering, design §3); the
        // lookup above only resolves which organization that is.
        var acceptedAudit = AuditEntry.Create(
            info.OrganizationId, caller.Id, AuditActions.InvitationAccepted,
            info.InvitationId.ToString(), audit,
            ("email", info.Email), ("role", info.Role.ToString()));
        var deniedAudit = AuditEntry.Create(
            info.OrganizationId, caller.Id, AuditActions.InvitationAcceptDenied,
            info.InvitationId.ToString(), audit,
            ("email", info.Email), ("role", info.Role.ToString()));
        var outcome = await bootstrap.AcceptInvitationAsync(
            new AcceptInvitationCommand(
                tokenHash, caller.Id, caller.Email,
                clock.GetUtcNow().UtcDateTime, acceptedAudit, deniedAudit),
            ct);
        switch (outcome)
        {
            case AcceptInvitationOutcome.NotFound:
                return MembershipAccessErrors.InvitationNotFound<AuthResponse>();
            case AcceptInvitationOutcome.AlreadyAccepted:
                return IdentityResult<AuthResponse>.Failure(
                    409, "invitation.already_accepted",
                    "This invitation has already been accepted.");
            case AcceptInvitationOutcome.Expired:
                return IdentityResult<AuthResponse>.Failure(
                    410, "invitation.expired", "This invitation has expired.");
            case AcceptInvitationOutcome.EmailMismatch:
                return IdentityResult<AuthResponse>.Failure(
                    403, "invitation.email_mismatch",
                    "This invitation was issued to a different email address.");
            case AcceptInvitationOutcome.AlreadyMember:
                return IdentityResult<AuthResponse>.Failure(
                    409, "invitation.already_member",
                    "You are already a member of this organization.");
        }

        // Fresh token pair scoped to the joined organization; the refresh
        // chain records the org (decision 5).
        var memberships = await bootstrap.GetMembershipsForUserAsync(caller.Id, ct);
        var active = memberships.FirstOrDefault(
            m => m.OrganizationId == info.OrganizationId);
        var issuer = new SessionIssuer(tokens, refreshTokens, clock);
        var pair = await issuer.IssueAsync(caller, active, ct);
        return IdentityResult<AuthResponse>.Success(
            issuer.ToAuthResponse(caller, memberships, active, pair));
    }
}

public sealed class SwitchOrganization(
    ITenantContext tenant,
    ITenantScope tenantScope,
    IUserStore users,
    IMembershipBootstrap memberships,
    ITokenService tokens,
    IRefreshTokenStore refreshTokens,
    IAuditWriter auditWriter,
    TimeProvider clock)
{
    public async Task<IdentityResult<AuthResponse>> ExecuteAsync(
        SwitchOrganizationRequest request, RequestAuditContext audit, CancellationToken ct)
    {
        var caller = await users.FindByIdAsync(tenant.UserId!.Value, ct);
        if (caller is null)
        {
            return IdentityErrors.InvalidCredentials<AuthResponse>();
        }

        // The named organization is a request, re-validated against
        // membership read under UserId context (own rows only, ADR-009).
        var targetOrganizationId = request.OrganizationId!.Value;
        var userMemberships =
            await memberships.GetMembershipsForUserAsync(caller.Id, ct);
        var target = userMemberships.FirstOrDefault(
            m => m.OrganizationId == targetOrganizationId);
        if (target is null)
        {
            // US-1: 403 and the attempt is audited — under the caller's
            // current org, never the target org (an attacker must not
            // write into a victim tenant's audit log). No-org callers
            // have no tenant to audit under: structured log only.
            if (tenant.OrganizationId is { } currentOrganizationId)
            {
                await auditWriter.WriteAsync(
                    AuditEntry.Create(
                        currentOrganizationId, caller.Id,
                        AuditActions.OrganizationSwitchDenied,
                        targetOrganizationId.ToString(), audit,
                        ("targetOrganizationId",
                            targetOrganizationId.ToString())),
                    ct);
            }

            return IdentityResult<AuthResponse>.Failure(
                403, "tenant.forbidden",
                "You are not a member of that organization.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var presented = await refreshTokens.FindByHashAsync(
            tokens.HashRefreshToken(request.RefreshToken!), ct);
        if (presented is null || presented.UserId != caller.Id)
        {
            return IdentityErrors.InvalidRefreshToken<AuthResponse>();
        }

        if (presented.ReplacedById is not null)
        {
            await refreshTokens.RevokeChainAsync(presented, now, ct);
            return IdentityErrors.RefreshReuseDetected<AuthResponse>();
        }

        if (presented.RevokedUtc is not null || presented.ExpiresUtc <= now)
        {
            return IdentityErrors.InvalidRefreshToken<AuthResponse>();
        }

        var (plainText, hash) = tokens.GenerateRefreshToken();
        var successor = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = caller.Id,
            TokenHash = hash,
            ExpiresUtc = now + tokens.RefreshTokenLifetime,
            OrganizationId = target.OrganizationId,
        };

        // Ambient scope switches to the target org BEFORE the rotation
        // transaction opens its connection, so the session-context
        // interceptor and the audit insert see the target tenant
        // (ordering rule, T3 design §5). Audit is staged into the same
        // SaveChanges as the rotation: fail-closed (decision 4).
        using var scope = tenantScope.BeginOrganization(
            target.OrganizationId, caller.Id, target.Role);
        var staged = auditWriter.Stage(AuditEntry.Create(
            target.OrganizationId, caller.Id,
            AuditActions.OrganizationSwitched,
            target.OrganizationId.ToString(), audit,
            ("fromOrganizationId", tenant.OrganizationId?.ToString())));
        if (!await refreshTokens.RotateAsync(presented, successor, now, ct))
        {
            auditWriter.Unstage(staged);
            var reloaded = await refreshTokens.FindByHashAsync(presented.TokenHash, ct);
            if (reloaded is not null)
            {
                await refreshTokens.RevokeChainAsync(reloaded, now, ct);
            }

            return IdentityErrors.RefreshReuseDetected<AuthResponse>();
        }

        var issuer = new SessionIssuer(tokens, refreshTokens, clock);
        return IdentityResult<AuthResponse>.Success(issuer.ToAuthResponse(
            caller,
            userMemberships,
            target,
            (tokens.MintAccessToken(caller, target), plainText)));
    }
}

public sealed class ListMembers(ITenantContext tenant, IMembershipAccessStore store)
{
    public async Task<IReadOnlyList<MemberDto>> ExecuteAsync(CancellationToken ct)
    {
        var members = await store.ListMembersAsync(
            tenant.RequireOrganizationId(), ct);
        return members
            .Select(m => new MemberDto(
                m.UserId, m.Email, m.DisplayName, m.Role.ToString()))
            .ToList();
    }
}

public sealed class ChangeMemberRole(
    ITenantContext tenant, IMembershipAccessStore store)
{
    public async Task<IdentityResult<MemberDto>> ExecuteAsync(
        Guid targetUserId,
        ChangeMemberRoleRequest request,
        RequestAuditContext audit,
        CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        RoleParsing.TryParse(request.Role, out var newRole);
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.MemberRoleChanged,
            targetUserId.ToString(), audit);
        var outcome = await store.ChangeMemberRoleAsync(
            organizationId, targetUserId, newRole, auditEntry, ct);
        return outcome switch
        {
            MemberMutationOutcome.Done or MemberMutationOutcome.NoOp =>
                IdentityResult<MemberDto>.Success(
                    await LoadMemberAsync(organizationId, targetUserId, ct)),
            MemberMutationOutcome.LastOwner =>
                IdentityResult<MemberDto>.Failure(
                    409, "membership.last_owner",
                    "The last Owner of an organization cannot be demoted."),
            _ => MembershipAccessErrors.MemberNotFound<MemberDto>(),
        };
    }

    private async Task<MemberDto> LoadMemberAsync(
        Guid organizationId, Guid userId, CancellationToken ct)
    {
        var members = await store.ListMembersAsync(organizationId, ct);
        var member = members.First(m => m.UserId == userId);
        return new MemberDto(
            member.UserId, member.Email, member.DisplayName, member.Role.ToString());
    }
}

public sealed class RemoveMember(
    ITenantContext tenant, IMembershipAccessStore store, TimeProvider clock)
{
    public async Task<IdentityResult<bool>> ExecuteAsync(
        Guid targetUserId, RequestAuditContext audit, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.MemberRemoved,
            targetUserId.ToString(), audit);
        var outcome = await store.RemoveMemberAsync(
            organizationId, targetUserId,
            clock.GetUtcNow().UtcDateTime, auditEntry, ct);
        return outcome switch
        {
            MemberMutationOutcome.Done =>
                IdentityResult<bool>.Success(true),
            MemberMutationOutcome.LastOwner =>
                IdentityResult<bool>.Failure(
                    409, "membership.last_owner",
                    "The last Owner of an organization cannot be removed."),
            _ => MembershipAccessErrors.MemberNotFound<bool>(),
        };
    }
}

public sealed class GetCurrentOrganization(
    ITenantContext tenant, IMembershipAccessStore store)
{
    public async Task<IdentityResult<OrganizationDto>> ExecuteAsync(CancellationToken ct)
    {
        var organization = await store.GetOrganizationAsync(
            tenant.RequireOrganizationId(), ct);
        return organization is null
            ? IdentityResult<OrganizationDto>.Failure(
                404, "resource.not_found", "Organization not found.")
            : IdentityResult<OrganizationDto>.Success(new OrganizationDto(
                organization.Id,
                organization.Name,
                organization.ReportingCurrency,
                organization.Sensitivity.ToString()));
    }
}

public sealed class ListAuditLogs(ITenantContext tenant, IMembershipAccessStore store)
{
    public async Task<PagedResponse<AuditLogDto>> ExecuteAsync(
        string? action,
        Guid? actorUserId,
        DateTime? fromUtc,
        DateTime? toUtc,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await store.ListAuditLogsAsync(
            tenant.RequireOrganizationId(), action, actorUserId,
            fromUtc, toUtc, page, pageSize, ct);
        return new PagedResponse<AuditLogDto>(
            items.Select(a => new AuditLogDto(
                a.Id, a.UserId, a.Action, a.Target,
                a.DetailJson, a.CorrelationId, a.CreatedUtc)).ToList(),
            page, pageSize, total);
    }
}
