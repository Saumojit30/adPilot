using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.Application.Identity;

public static class ApplicationServiceCollectionExtensions
{
    /// <summary>Validators + T2 identity use cases (scoped, per request).</summary>
    public static IServiceCollection AddAdPilotApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssemblyContaining<RegisterRequestValidator>(
            ServiceLifetime.Scoped);
        services.AddScoped<RegisterUser>();
        services.AddScoped<LoginUser>();
        services.AddScoped<RefreshSession>();
        services.AddScoped<LogoutUser>();
        services.AddScoped<CreateOrganization>();
        services.AddScoped<GetMe>();
        return services;
    }
}
