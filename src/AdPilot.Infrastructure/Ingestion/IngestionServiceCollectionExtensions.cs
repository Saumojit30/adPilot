using System.Globalization;
using AdPilot.Application.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdPilot.Infrastructure.Ingestion;

/// <summary>
/// T6 ingestion registration for Api + Worker. Config: Sync:Enabled
/// (default true), Sync:TickMinutes, Sync:OverlapDays,
/// Sync:StaleRunningMinutes, Sync:RawRetentionDays; Fx:Rates entries
/// keyed FROM_TO (e.g. Fx:Rates:EUR_INR=90.5) merge over the seeded
/// INR/USD table. Defaults are the approved decisions.
/// </summary>
public static class IngestionServiceCollectionExtensions
{
    public static IServiceCollection AddAdPilotIngestion(
        this IServiceCollection services, IConfiguration configuration)
    {
        var defaults = new SyncOptions();
        var options = defaults with
        {
            Enabled = ParseBool(configuration["Sync:Enabled"], defaults.Enabled),
            TickInterval = TimeSpan.FromMinutes(
                ParseInt(configuration["Sync:TickMinutes"],
                    (int)defaults.TickInterval.TotalMinutes)),
            OverlapDays = ParseInt(
                configuration["Sync:OverlapDays"], defaults.OverlapDays),
            StaleRunningTimeout = TimeSpan.FromMinutes(
                ParseInt(configuration["Sync:StaleRunningMinutes"],
                    (int)defaults.StaleRunningTimeout.TotalMinutes)),
            RawRetentionDays = ParseInt(
                configuration["Sync:RawRetentionDays"],
                defaults.RawRetentionDays),
        };
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<IFxRateProvider>(
            new StaticFxRateProvider(ParseFxOverrides(configuration)));
        services.AddSingleton<ISyncCompletionHook, NoOpSyncCompletionHook>();
        services.AddScoped<ISyncStore, EfSyncStore>();
        services.AddScoped<SyncQueueService>();
        services.AddScoped<SyncExecutor>();
        services.AddScoped<QueueSync>();
        services.AddScoped<ListSyncRuns>();
        services.AddSingleton<SyncScheduler>();
        return services;
    }

    private static Dictionary<(string, string), decimal> ParseFxOverrides(
        IConfiguration configuration)
    {
        var overrides = new Dictionary<(string, string), decimal>();
        foreach (var entry in configuration.GetSection("Fx:Rates").GetChildren())
        {
            var parts = entry.Key.Split('_');
            if (parts.Length == 2
                && decimal.TryParse(
                    entry.Value, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out var rate)
                && rate > 0)
            {
                overrides[(parts[0], parts[1])] = rate;
            }
        }

        return overrides;
    }

    private static bool ParseBool(string? value, bool fallback) =>
        bool.TryParse(value, out var parsed) ? parsed : fallback;

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(
            value, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var parsed) && parsed > 0
            ? parsed
            : fallback;
}
