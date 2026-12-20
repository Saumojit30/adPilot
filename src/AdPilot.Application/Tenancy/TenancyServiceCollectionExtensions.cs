using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.Application.Tenancy;

public static class TenancyServiceCollectionExtensions
{
    /// <summary>
    /// Ambient tenant context/scope as one singleton instance behind
    /// both interfaces, so the EF filter, SaveChanges stamping and
    /// session-context interceptor can never disagree (design §2).
    /// </summary>
    public static IServiceCollection AddAdPilotTenancy(
        this IServiceCollection services)
    {
        services.AddSingleton<AmbientTenantContext>();
        services.AddSingleton<ITenantContext>(
            sp => sp.GetRequiredService<AmbientTenantContext>());
        services.AddSingleton<ITenantScope>(
            sp => sp.GetRequiredService<AmbientTenantContext>());
        return services;
    }
}
