using AdPilot.Application.Tenancy;
using Microsoft.AspNetCore.Authorization;

namespace AdPilot.Api.Tenancy;

/// <summary>
/// Permission policy requirement/handler (FR-1.5, T3 decision 3:
/// minimal scaffolding). The handler reads the role from
/// ITenantContext — populated only from validated claims — never
/// from client input. Controllers declare a permission policy,
/// never a role (architecture §3). T4 adds more permissions.
/// </summary>
public sealed class PermissionRequirement(string permission)
    : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
}

public sealed class PermissionAuthorizationHandler(ITenantContext tenant)
    : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (tenant.HasTenant
            && Permissions.IsGranted(tenant.Role, requirement.Permission))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
