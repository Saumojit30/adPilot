using System.Text;
using AdPilot.Application.Mcp;
using AdPilot.Domain;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AdPilot.Infrastructure.Mcp;

// T12 report tokens (design §3, decision 2): HS256 JWT, issuer
// adpilot, audience mcp, scope read, 10-minute expiry, dedicated
// Mcp:SigningKey shared only Worker↔Mcp (T14 mint-at-claim). The user access token
// (aud adpilot-api) fails validation here — SEC-6. Validation is
// fail-closed: signature, issuer, audience, lifetime (≤60s skew),
// scope, and claim presence/parseability all required.

public sealed class ReportTokenService(McpOptions options, TimeProvider clock)
    : IReportTokenService
{
    public const string Issuer = "adpilot";
    public const string Audience = "mcp";
    public const string Scope = "read";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly SymmetricSecurityKey _signingKey =
        new(Encoding.UTF8.GetBytes(options.SigningKey));

    public string Mint(
        Guid userId, Guid organizationId, Role role, Guid reportId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.Add(Lifetime),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString(),
                ["org_id"] = organizationId.ToString(),
                ["role"] = role.ToString(),
                ["report_id"] = reportId.ToString(),
                ["scope"] = Scope,
            },
            SigningCredentials = new SigningCredentials(
                _signingKey, SecurityAlgorithms.HmacSha256),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public async Task<ReportTokenClaims?> ValidateAsync(
        string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ClockSkew = TimeSpan.FromSeconds(60),
                // Lifetime judged by the injected clock, not wall
                // time, so expiry is deterministic under test.
                LifetimeValidator = (notBefore, expires, _, parameters) =>
                {
                    var now = clock.GetUtcNow().UtcDateTime;
                    return expires.HasValue
                        && expires.Value > now - parameters.ClockSkew
                        && (!notBefore.HasValue
                            || notBefore.Value <= now + parameters.ClockSkew);
                },
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = _signingKey,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            });
        if (!result.IsValid)
        {
            return null;
        }

        var claims = result.Claims;
        if (!TryGuid(claims, JwtRegisteredClaimNames.Sub, out var userId)
            || !TryGuid(claims, "org_id", out var organizationId)
            || !TryGuid(claims, "report_id", out var reportId)
            || !TryRole(claims, out var role)
            || !claims.TryGetValue("scope", out var scope)
            || scope?.ToString() != Scope)
        {
            return null;
        }

        return new ReportTokenClaims(userId, organizationId, role, reportId);
    }

    private static bool TryGuid(
        IDictionary<string, object> claims, string name, out Guid value)
    {
        value = default;
        return claims.TryGetValue(name, out var raw)
            && Guid.TryParse(raw?.ToString(), out value)
            && value != Guid.Empty;
    }

    private static bool TryRole(
        IDictionary<string, object> claims, out Role role)
    {
        role = default;
        if (!claims.TryGetValue("role", out var raw))
        {
            return false;
        }

        // Exact enum names only; numeric strings are not roles.
        var text = raw?.ToString();
        foreach (var name in Enum.GetNames<Role>())
        {
            if (string.Equals(name, text, StringComparison.Ordinal))
            {
                role = Enum.Parse<Role>(name);
                return true;
            }
        }

        return false;
    }
}
