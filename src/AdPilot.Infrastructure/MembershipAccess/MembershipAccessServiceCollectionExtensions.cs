using AdPilot.Application.MembershipAccess;
using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.Infrastructure.MembershipAccess;

/// <summary>T4 membership-access implementations (audit, delivery, store).</summary>
public static class MembershipAccessServiceCollectionExtensions
{
    public static IServiceCollection AddAdPilotMembershipAccess(
        this IServiceCollection services)
    {
        services.AddScoped<IAuditWriter, EfAuditWriter>();
        services.AddScoped<IInvitationDelivery, ReturnLinkInvitationDelivery>();
        services.AddScoped<IMembershipAccessStore, EfMembershipAccessStore>();
        return services;
    }
}
