namespace AdPilot.Worker;

/// <summary>T0 placeholder hosted service: proves the worker starts and logs.</summary>
public sealed class WorkerHeartbeatService(ILogger<WorkerHeartbeatService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("AdPilot.Worker started; no jobs registered yet (T6 adds sync).");
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("AdPilot.Worker stopping.");
        }
    }
}
