using AdPilot.Application.Ingestion;

namespace AdPilot.Worker;

/// <summary>
/// T6 sync loop (FR-3.1, decision 6): replaces the T0 heartbeat.
/// Ticks immediately, then every Sync:TickMinutes (default 1): the scheduler
/// loops organizations with per-org tenant scopes, queues due daily
/// syncs, executes queued runs, reclaims stale runs and purges raw
/// payloads past retention. A tick failure logs and the loop
/// continues; shutdown cancels between accounts/pages and leaves
/// runs for stale reclaim — never half-written metrics.
/// </summary>
public sealed class SyncWorkerService(
    SyncScheduler scheduler,
    SyncOptions options,
    TimeProvider clock,
    ILogger<SyncWorkerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "AdPilot.Worker sync loop started (enabled={Enabled}, " +
            "tick={Tick}).",
            options.Enabled, options.TickInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var report = await scheduler.RunTickAsync(stoppingToken);
                logger.LogInformation(
                    "Sync tick: orgs={Organizations} queued={Queued} " +
                    "succeeded={Succeeded} failed={Failed} " +
                    "reclaimed={Reclaimed} rawPurged={RawPurged} " +
                    "anomaliesCreated={AnomaliesCreated} " +
                    "anomalySweepRan={AnomalySweepRan}.",
                    report.Organizations, report.Queued, report.Succeeded,
                    report.Failed, report.Reclaimed, report.RawPurged,
                    report.AnomaliesCreated, report.AnomalySweepRan);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Sync tick failed; loop continues.");
            }

            try
            {
                await Task.Delay(options.TickInterval, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("AdPilot.Worker sync loop stopping.");
    }
}
