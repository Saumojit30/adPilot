namespace AdPilot.Application.MembershipAccess;

// T4 request/response DTOs (api-contract Identity catalogue + flagged
// invitation list/resend/revoke additions, design §3). SwitchOrganization
// is the SINGLE allow-listed tenant-id-bearing request DTO in the system
// (design §4): the organization id is a request re-validated against
// membership, never trusted context. No other DTO carries a tenant id.

public sealed record CreateInvitationRequest(string? Email, string? Role);

public sealed record InvitationDto(
    Guid Id,
    string Email,
    string Role,
    DateTime ExpiresUtc,
    string? AcceptUrl);

public sealed record InvitationListItemDto(
    Guid Id,
    string Email,
    string Role,
    DateTime ExpiresUtc,
    Guid? InvitedByUserId);

public sealed record SwitchOrganizationRequest(
    Guid? OrganizationId, string? RefreshToken);

public sealed record ChangeMemberRoleRequest(string? Role);

public sealed record MemberDto(
    Guid UserId, string Email, string DisplayName, string Role);

public sealed record AuditLogDto(
    Guid Id,
    Guid? ActorUserId,
    string Action,
    string Target,
    string? DetailJson,
    string? CorrelationId,
    DateTime CreatedUtc);

/// <summary>Pagination envelope (api-contract conventions).</summary>
public sealed record PagedResponse<T>(
    IReadOnlyList<T> Items, int Page, int PageSize, int Total);
