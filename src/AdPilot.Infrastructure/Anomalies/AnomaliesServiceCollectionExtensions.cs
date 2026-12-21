using System.Globalization;
using AdPilot.Application.Anomalies;
using AdPilot.Application.Ingestion;
using AdPilot.Infrastructure.Analytics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AdPilot.Infrastructure.Anomalies;

/// <summary>
/// T10 registration for Api + Worker: store, evaluator, lifecycle
/// use cases, and the composite sync-completion hook (design §4:
/// cache invalidation then anomaly evaluation, isolated failures).
/// Register AFTER AddAdPilotAnalytics so the composite replaces the
/// cache-only hook. Config: Anomaly:Enabled (sweep, default true),
/// Anomaly:SweepDays (default 7), Anomaly:SweepMinutes (default 60).
/// </summary>
public static class AnomaliesServiceCollectionExtensions
{
    public static IServiceCollection AddAdPilotAnomalies(
        this IServiceCollection services,
        IConfiguration configuration,
        bool registerSyncHook = true)
    {
        var defaults = new AnomalyOptions();
        services.AddSingleton(defaults with
        {
            Enabled = bool.TryParse(
                configuration["Anomaly:Enabled"], out var enabled)
                ? enabled
                : defaults.Enabled,
            SweepDays = int.TryParse(
                    configuration["Anomaly:SweepDays"],
                    NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var sweepDays) && sweepDays > 0
                ? sweepDays
                : defaults.SweepDays,
            SweepInterval = TimeSpan.FromMinutes(
                int.TryParse(
                    configuration["Anomaly:SweepMinutes"],
                    NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var sweepMinutes) && sweepMinutes > 0
                    ? sweepMinutes
                    : (int)defaults.SweepInterval.TotalMinutes),
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IAnomalyStore, EfAnomalyStore>();
        services.AddScoped<IAnomalyEvaluator, EfAnomalyEvaluator>();
        services.AddScoped<ListAnomalies>();
        services.AddScoped<AcknowledgeAnomaly>();
        services.AddScoped<SnoozeAnomaly>();
        services.AddScoped<DismissAnomaly>();
        // T12: the Mcp host registers anomalies read-only without
        // ingestion, so it must not pull the sync hook (which needs
        // ISyncStore) into its composition.
        if (registerSyncHook)
        {
            services.Replace(ServiceDescriptor.Scoped<
                ISyncCompletionHook, CompositeSyncCompletionHook>());
        }
        return services;
    }
}

/// <summary>
/// T6 seam composed (design §4): T7 cache invalidation, then T10
/// anomaly evaluation over the sync window + baseline shadow. Each
/// is isolated — one failing never blocks the other or the committed
/// sync (existing hook contract; the sweep self-heals a missed
/// evaluation).
/// </summary>
public sealed class CompositeSyncCompletionHook(
    CacheInvalidationSyncHook cacheInvalidation,
    IAnomalyEvaluator evaluator,
    ISyncStore syncStore,
    ILogger<CompositeSyncCompletionHook> logger) : ISyncCompletionHook
{
    public async Task OnSyncSucceededAsync(
        Guid organizationId, Guid adAccountId, Guid syncRunId,
        CancellationToken ct)
    {
        await cacheInvalidation.OnSyncSucceededAsync(
            organizationId, adAccountId, syncRunId, ct);
        try
        {
            var run = await syncStore.FindRunAsync(syncRunId, ct);
            if (run is null)
            {
                return;
            }

            var report = await evaluator.EvaluateAccountAsync(
                organizationId, adAccountId, run.FromDate, run.ToDate, ct);
            if (report.Created > 0 || report.AutoResolved > 0)
            {
                logger.LogInformation(
                    "Anomaly evaluation after sync {SyncRunId}: " +
                    "created={Created} updated={Updated} " +
                    "autoResolved={AutoResolved}.",
                    syncRunId, report.Created, report.Updated,
                    report.AutoResolved);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Anomaly evaluation after sync {SyncRunId} failed; " +
                "the hourly sweep will re-evaluate.",
                syncRunId);
        }
    }
}
