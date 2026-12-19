using AdPilot.Domain;

namespace AdPilot.Application.Identity;

public enum PasswordVerification
{
    Failed,
    Success,
    SuccessRehashNeeded,
}

/// <summary>
/// Password hashing behind an interface (decision 1: framework PBKDF2
/// hasher; Argon2id could slot in later without touching use cases).
/// </summary>
public interface IPasswordHasher
{
    string Hash(string password);

    PasswordVerification Verify(string passwordHash, string password);

    /// <summary>
    /// A real hash of a throwaway password. Login verifies against this
    /// when the email has no account, so response timing does not reveal
    /// account existence (design.md §2).
    /// </summary>
    string DummyHash { get; }
}

/// <summary>One membership row as the identity use cases need it.</summary>
public sealed record MembershipInfo(
    Guid OrganizationId,
    string OrganizationName,
    Role Role,
    DateTime OrganizationCreatedUtc);

/// <summary>Access-token minting and refresh-token generation (ADR-005).</summary>
public interface ITokenService
{
    int AccessTokenLifetimeSeconds { get; }
    TimeSpan RefreshTokenLifetime { get; }

    /// <summary>
    /// Mints a JWT with sub, and org_id + role when an active
    /// organization exists (absent for a zero-membership user, §4).
    /// </summary>
    string MintAccessToken(AppUser user, MembershipInfo? activeOrganization);

    /// <summary>256-bit random opaque token; only its hash is stored.</summary>
    (string PlainText, string Hash) GenerateRefreshToken();

    string HashRefreshToken(string plainText);
}

public interface IUserStore
{
    Task<AppUser?> FindByEmailAsync(string normalizedEmail, CancellationToken ct);
    Task<AppUser?> FindByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Returns false when the email unique index rejects the insert.</summary>
    Task<bool> AddAsync(AppUser user, CancellationToken ct);

    Task UpdatePasswordHashAsync(Guid userId, string passwordHash, CancellationToken ct);
}

public interface IRefreshTokenStore
{
    Task AddAsync(RefreshToken token, CancellationToken ct);
    Task<RefreshToken?> FindByHashAsync(string tokenHash, CancellationToken ct);

    /// <summary>
    /// Atomically revokes <paramref name="current"/> (RevokedUtc +
    /// ReplacedById) and inserts <paramref name="successor"/> in one
    /// transaction. Returns false if the current token was no longer
    /// active (concurrent refresh — treated as reuse by the caller).
    /// </summary>
    Task<bool> RotateAsync(
        RefreshToken current, RefreshToken successor, DateTime nowUtc, CancellationToken ct);

    Task RevokeAsync(RefreshToken token, DateTime nowUtc, CancellationToken ct);

    /// <summary>Revokes a token and every token descended from it via ReplacedById.</summary>
    Task RevokeChainAsync(RefreshToken start, DateTime nowUtc, CancellationToken ct);
}

/// <summary>
/// The two ADR-009 bootstrap paths, narrow and named (design.md §5).
/// T3 replaces the internals with ITenantContext + session-context
/// interceptor; callers do not change.
/// </summary>
public interface IMembershipBootstrap
{
    /// <summary>
    /// Reads the user's memberships under UserId session context only
    /// (set after password verification), so Membership's dual FILTER
    /// predicate returns exactly that user's rows.
    /// </summary>
    Task<IReadOnlyList<MembershipInfo>> GetMembershipsForUserAsync(
        Guid userId, CancellationToken ct);

    /// <summary>
    /// Inserts Organization + Owner Membership in one transaction on a
    /// connection with OrganizationId session context set server-side to
    /// the app-generated organization GUID (org-only BLOCK predicate).
    /// </summary>
    Task CreateOrganizationWithOwnerAsync(
        Organization organization, Guid ownerUserId, CancellationToken ct);
}
