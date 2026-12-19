namespace AdPilot.Application.Identity;

/// <summary>
/// Auth configuration (design.md §3/§7). Signing key and lifetimes come
/// from configuration (<c>Auth:*</c>); the key is a secret supplied via
/// user-secrets/environment locally and Key Vault on Azure (NFR-2), never
/// committed. HS256 for v1 (decision 4, approved 2026-12-20); revisit
/// RS256 at T12 when MCP report tokens need verify-without-mint.
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Issuer { get; set; } = "adpilot";
    public string Audience { get; set; } = "adpilot-api";
    public string SigningKey { get; set; } = string.Empty;
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 7;

    /// <summary>Login rate limit: attempts per window per IP+email (FR-1.1).</summary>
    public int LoginRateLimitPermitLimit { get; set; } = 5;
    public int LoginRateLimitWindowSeconds { get; set; } = 60;
}
