using AdPilot.Application.AdAccounts;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.Application.Identity;

public static class ApplicationServiceCollectionExtensions
{
    /// <summary>Validators + use cases (scoped, per request) + tenancy.</summary>
    public static IServiceCollection AddAdPilotApplication(this IServiceCollection services)
    {
        services.AddAdPilotTenancy();
        services.AddValidatorsFromAssemblyContaining<RegisterRequestValidator>(
            ServiceLifetime.Scoped);
        services.AddScoped<RegisterUser>();
        services.AddScoped<LoginUser>();
        services.AddScoped<RefreshSession>();
        services.AddScoped<LogoutUser>();
        services.AddScoped<CreateOrganization>();
        services.AddScoped<GetMe>();
        services.AddScoped<ListAdAccounts>();
        services.AddScoped<GetAdAccount>();
        // T5 connect/disconnect (FR-2.1).
        services.AddScoped<ConnectAdAccount>();
        services.AddScoped<DisconnectAdAccount>();
        // T4 membership access (FR-1.3–FR-1.6).
        services.AddScoped<CreateInvitation>();
        services.AddScoped<ListInvitations>();
        services.AddScoped<ResendInvitation>();
        services.AddScoped<RevokeInvitation>();
        services.AddScoped<AcceptInvitation>();
        services.AddScoped<SwitchOrganization>();
        services.AddScoped<ListMembers>();
        services.AddScoped<ChangeMemberRole>();
        services.AddScoped<RemoveMember>();
        services.AddScoped<GetCurrentOrganization>();
        services.AddScoped<ListAuditLogs>();
        return services;
    }
}
