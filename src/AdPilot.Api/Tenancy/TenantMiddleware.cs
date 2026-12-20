using System.Security.Claims;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Api.Tenancy;

/// <summary>
/// Claims -> ambient tenant scope, per request (T3 design §1). Runs
/// after authentication; reads ONLY validated token claims
/// (sub/org_id/role). Unparseable org/role fails closed to no-tenant,
/// never guessed. Anonymous endpoints get an empty scope. This is
/// the only Api code allowed to read the org_id claim (architecture
/// scan); controllers/use cases consume ITenantContext.
/// </summary>
public sealed class TenantMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, AmbientTenantContext tenant)
    {
        using var scope = tenant.Begin(FromClaims(context.User));
        await next(context);
    }

    internal static TenantState FromClaims(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true
            || !Guid.TryParse(user.FindFirstValue("sub"), out var userId))
        {
            return TenantState.Empty;
        }

        var organizationId = Guid.TryParse(
            user.FindFirstValue("org_id"), out var orgId)
            ? orgId
            : (Guid?)null;
        var role = organizationId is not null
                   && Enum.TryParse<Role>(
                       user.FindFirstValue("role"), ignoreCase: false, out var parsed)
            ? parsed
            : (Role?)null;

        // Org without a parseable role is not a usable tenant: fail
        // closed to user-only rather than guessing permissions.
        return organizationId is not null && role is not null
            ? new TenantState(organizationId, userId, role)
            : new TenantState(null, userId, null);
    }
}
