using System.Security.Cryptography;
using System.Text;
using AdPilot.Application.Identity;
using AdPilot.Domain;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AdPilot.Infrastructure.Identity;

/// <summary>
/// JWT access tokens (HS256, decision 4 approved 2026-12-20) and opaque
/// refresh tokens (ADR-005). Signing key/issuer/audience/lifetimes come
/// from AuthOptions (configuration); the key is never logged.
/// </summary>
public sealed class JwtTokenService(AuthOptions options, TimeProvider clock) : ITokenService
{
    private readonly SymmetricSecurityKey _signingKey =
        new(Encoding.UTF8.GetBytes(options.SigningKey));

    public int AccessTokenLifetimeSeconds => options.AccessTokenMinutes * 60;

    public TimeSpan RefreshTokenLifetime => TimeSpan.FromDays(options.RefreshTokenDays);

    public string MintAccessToken(AppUser user, MembershipInfo? activeOrganization)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var claims = new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
            [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString(),
        };
        if (activeOrganization is not null)
        {
            claims["org_id"] = activeOrganization.OrganizationId.ToString();
            claims["role"] = activeOrganization.Role.ToString();
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(options.AccessTokenMinutes),
            Claims = claims,
            SigningCredentials = new SigningCredentials(
                _signingKey, SecurityAlgorithms.HmacSha256),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public (string PlainText, string Hash) GenerateRefreshToken() =>
        GenerateOpaqueToken();

    public string HashRefreshToken(string plainText) =>
        HashOpaqueToken(plainText);

    public (string PlainText, string Hash) GenerateOpaqueToken()
    {
        // 256-bit random, base64url for transport; only the hash is stored.
        var plainText = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (plainText, HashOpaqueToken(plainText));
    }

    public string HashOpaqueToken(string plainText) =>
        Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(plainText))).ToLowerInvariant();
}
