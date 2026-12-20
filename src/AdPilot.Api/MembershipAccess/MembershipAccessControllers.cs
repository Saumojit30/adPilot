using AdPilot.Api.Diagnostics;
using AdPilot.Api.Identity;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.MembershipAccess;

// T4 endpoints (FR-1.3–FR-1.6). Controllers declare permission policies,
// never roles; switch/accept are authenticated-only by necessity (the
// caller may hold a no-org token) with authorization inside the use
// case (design §2). Tenant identity comes only from ITenantContext.

internal static class AuditContextFactory
{
    public static RequestAuditContext From(HttpContext context) => new(
        context.Items.TryGetValue(CorrelationId.HeaderName, out var value)
            ? value as string
            : null,
        context.Connection.RemoteIpAddress?.ToString());
}

[ApiController]
[Route("api/v1/organizations/current")]
[Authorize]
public sealed class CurrentOrganizationController(
    GetCurrentOrganization getCurrent,
    ListMembers listMembers,
    ChangeMemberRole changeRole,
    RemoveMember removeMember,
    CreateInvitation createInvitation,
    ListInvitations listInvitations,
    ResendInvitation resendInvitation,
    RevokeInvitation revokeInvitation,
    IValidator<CreateInvitationRequest> createInvitationValidator,
    IValidator<ChangeMemberRoleRequest> changeRoleValidator) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = Permissions.OrganizationsCurrentRead)]
    public async Task<IActionResult> GetCurrent(CancellationToken ct)
    {
        var result = await getCurrent.ExecuteAsync(ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpGet("members")]
    [Authorize(Policy = Permissions.MembersRead)]
    public async Task<IActionResult> Members(CancellationToken ct) =>
        Ok(await listMembers.ExecuteAsync(ct));

    [HttpPatch("members/{userId:guid}")]
    [Authorize(Policy = Permissions.MembersRoleChange)]
    public async Task<IActionResult> ChangeRole(
        Guid userId, ChangeMemberRoleRequest request, CancellationToken ct)
    {
        var validation = await changeRoleValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await changeRole.ExecuteAsync(
            userId, request, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpDelete("members/{userId:guid}")]
    [Authorize(Policy = Permissions.MembersRemove)]
    public async Task<IActionResult> Remove(Guid userId, CancellationToken ct)
    {
        var result = await removeMember.ExecuteAsync(
            userId, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? NoContent()
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("invitations")]
    [Authorize(Policy = Permissions.InvitationsManage)]
    public async Task<IActionResult> Invite(
        CreateInvitationRequest request, CancellationToken ct)
    {
        var validation = await createInvitationValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await createInvitation.ExecuteAsync(
            request, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? StatusCode(result.Status, result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpGet("invitations")]
    [Authorize(Policy = Permissions.InvitationsManage)]
    public async Task<IActionResult> Invitations(CancellationToken ct) =>
        Ok(await listInvitations.ExecuteAsync(ct));

    [HttpPost("invitations/{id:guid}/resend")]
    [Authorize(Policy = Permissions.InvitationsManage)]
    public async Task<IActionResult> Resend(Guid id, CancellationToken ct)
    {
        var result = await resendInvitation.ExecuteAsync(
            id, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpDelete("invitations/{id:guid}")]
    [Authorize(Policy = Permissions.InvitationsManage)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        var result = await revokeInvitation.ExecuteAsync(
            id, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }
}

[ApiController]
[Route("api/v1/invitations")]
[Authorize]
public sealed class InvitationAcceptController(AcceptInvitation accept)
    : ControllerBase
{
    // Authenticated-only (allow-listed): authorization is the token +
    // email-match check inside the use case (design §2/§3).
    [HttpPost("{token}/accept")]
    public async Task<IActionResult> Accept(string token, CancellationToken ct)
    {
        var result = await accept.ExecuteAsync(
            token, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }
}

[ApiController]
[Route("api/v1/audit-logs")]
[Authorize(Policy = Permissions.AuditRead)]
public sealed class AuditLogsController(ListAuditLogs listAuditLogs)
    : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? action,
        [FromQuery] Guid? actorUserId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default) =>
        Ok(await listAuditLogs.ExecuteAsync(
            action, actorUserId, from, to, page, pageSize, ct));
}
