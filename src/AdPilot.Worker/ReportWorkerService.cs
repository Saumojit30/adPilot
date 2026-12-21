using AdPilot.Application.Reports;

namespace AdPilot.Worker;

/// <summary>
/// T14 report generation loop (FR-6.3, ADR-006, design §3): ticks
/// immediately, then every Reports:TickSeconds (default 10 —
/// generation latency is user-visible). Each tick claims Queued
/// reports per-org, mints the report token at claim time, calls the
/// ai-service, and persists outcomes atomically. A tick failure
/// logs and the loop continues; shutdown cancels between reports
/// and leaves Running rows for stale reclaim — never half-written.
/// </summary>
public sealed class ReportWorkerService(
    ReportGenerationScheduler scheduler,
    ReportOptions options,
    TimeProvider clock,
    ILogger<ReportWorkerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "AdPilot.Worker report loop started (enabled={Enabled}, " +
            "tick={Tick}).",
            options.Enabled, options.TickInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (options.Enabled)
            {
                try
                {
                    var report = await scheduler.RunTickAsync(stoppingToken);
                    if (report.Completed + report.Failed + report.Requeued
                        + report.Reclaimed > 0)
                    {
                        logger.LogInformation(
                            "Report tick: orgs={Organizations} " +
                            "completed={Completed} failed={Failed} " +
                            "requeued={Requeued} reclaimed={Reclaimed} " +
                            "skipped={Skipped}.",
                            report.Organizations, report.Completed,
                            report.Failed, report.Requeued,
                            report.Reclaimed, report.Skipped);
                    }
                }
                catch (OperationCanceledException)
                    when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Report tick failed; loop continues.");
                }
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

        logger.LogInformation("AdPilot.Worker report loop stopping.");
    }
}
