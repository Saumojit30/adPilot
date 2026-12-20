namespace AdPilot.Application.Identity;

// Request/response DTOs for the T2 identity endpoints
// (docs/api-contract.md). No DTO accepts a tenant, user or role value
// from the client: identity comes only from credentials / verified
// token claims (NFR-1).

public sealed record RegisterRequest(string? Email, string? Password, string? DisplayName);

public sealed record LoginRequest(string? Email, string? Password);

public sealed record RefreshRequest(string? RefreshToken);

public sealed record LogoutRequest(string? RefreshToken);

public sealed record CreateOrganizationRequest(
    string? Name, string? ReportingCurrency, string? Sensitivity);

public sealed record UserDto(Guid Id, string Email, string DisplayName);

public sealed record MembershipDto(Guid OrganizationId, string Name, string Role);

public sealed record ActiveOrganizationDto(Guid Id, string Name, string Role);

public sealed record OrganizationDto(
    Guid Id, string Name, string ReportingCurrency, string Sensitivity);

/// <summary>Login/refresh response shape from api-contract.md examples.</summary>
public sealed record AuthResponse(
    string AccessToken,
    string RefreshToken,
    int ExpiresInSeconds,
    UserDto User,
    ActiveOrganizationDto? ActiveOrganization,
    IReadOnlyList<MembershipDto> Memberships,
    // T8 decision 6 (additive): permissions for the active org's role,
    // from the server role->permission map; empty with no active org.
    IReadOnlyList<string> Permissions);

public sealed record RegisterResponse(UserDto User);

public sealed record CreateOrganizationResponse(
    OrganizationDto Organization,
    string AccessToken,
    string RefreshToken,
    int ExpiresInSeconds,
    UserDto User,
    ActiveOrganizationDto ActiveOrganization,
    IReadOnlyList<MembershipDto> Memberships,
    IReadOnlyList<string> Permissions);

public sealed record MeResponse(
    UserDto User,
    ActiveOrganizationDto? ActiveOrganization,
    IReadOnlyList<MembershipDto> Memberships,
    IReadOnlyList<string> Permissions);
