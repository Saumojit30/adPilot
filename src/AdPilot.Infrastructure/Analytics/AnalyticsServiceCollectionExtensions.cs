using System.Globalization;
using AdPilot.Application.Analytics;
using AdPilot.Application.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdPilot.Infrastructure.Analytics;

/// <summary>
/// T7 analytics registration for Api + Worker: aggregation store,
/// Redis cache (fail-open), stampede guard, and the sync-completion
/// hook replacing T6's no-op (design §6 — Worker executes syncs,
/// Api queues them; both register). Config: Analytics:CacheTtlMinutes
/// (default 15, decision 4), ConnectionStrings:Redis.
/// </summary>
public static class AnalyticsServiceCollectionExtensions
{
    public static IServiceCollection AddAdPilotAnalytics(
        this IServiceCollection services, IConfiguration configuration)
    {
        var defaults = new AnalyticsCacheOptions();
        var ttlMinutes = int.TryParse(
            configuration["Analytics:CacheTtlMinutes"],
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
            ? parsed
            : (int)defaults.Ttl.TotalMinutes;
        services.AddSingleton(defaults with
        {
            Ttl = TimeSpan.FromMinutes(ttlMinutes),
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AnalyticsStampedeGuard>();
        services.AddSingleton<RedisAnalyticsCache>();
        services.AddSingleton<IAnalyticsCache>(
            sp => sp.GetRequiredService<RedisAnalyticsCache>());
        services.AddSingleton<IAnalyticsCacheInvalidator>(
            sp => sp.GetRequiredService<RedisAnalyticsCache>());
        services.AddScoped<IAnalyticsStore, SqlAnalyticsStore>();
        services.AddScoped<AnalyticsService>();
        // Replace the T6 no-op hook regardless of registration order.
        // Concrete registration too: T10's composite hook wraps it.
        services.AddSingleton<CacheInvalidationSyncHook>();
        services.Replace(ServiceDescriptor.Singleton<ISyncCompletionHook>(
            sp => sp.GetRequiredService<CacheInvalidationSyncHook>()));
        return services;
    }
}
