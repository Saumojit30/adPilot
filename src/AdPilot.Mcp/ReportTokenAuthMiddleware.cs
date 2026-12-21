using System.Security.Claims;
using AdPilot.Application.Mcp;

namespace AdPilot.Mcp;

/// <summary>
/// Report-token gate for /mcp (T12 design §3): every MCP request
/// carries a bearer report token; validation failure is 401 with no
/// query and no audit row (no trusted org to attribute it to).
/// Verified claims are stashed for the transport's per-request
/// session configuration — tenant comes only from here (SEC-2).
/// /health/live stays anonymous and unchanged.
/// </summary>
public sealed class ReportTokenAuthMiddleware(
    RequestDelegate next,
    IReportTokenService tokens,
    ILogger<ReportTokenAuthMiddleware> logger)
{
    public const string ClaimsItemKey = "AdPilot.ReportTokenClaims";

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        var header = context.Request.Headers.Authorization.FirstOrDefault();
        var token = header is not null
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? header["Bearer ".Length..].Trim()
                : null;
        var claims = token is null
            ? null
            : await tokens.ValidateAsync(token, context.RequestAborted);
        if (claims is null)
        {
            // Structured log only; the token itself is never logged.
            logger.LogWarning(
                "MCP request rejected: missing or invalid report token.");
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.Response.WriteAsJsonAsync(new
            {
                code = "mcp.unauthorized",
                message = "A valid report token is required.",
            });
            return;
        }

        context.Items[ClaimsItemKey] = claims;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", claims.UserId.ToString()),
                new Claim("org_id", claims.OrganizationId.ToString()),
                new Claim("role", claims.Role.ToString()),
                new Claim("report_id", claims.ReportId.ToString()),
            ],
            authenticationType: "ReportToken"));
        await next(context);
    }
}
