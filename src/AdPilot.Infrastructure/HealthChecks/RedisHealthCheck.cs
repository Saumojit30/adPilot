using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace AdPilot.Infrastructure.HealthChecks;

/// <summary>
/// Readiness probe for Redis (T0). Connects with short timeouts and pings,
/// so an absent Redis fails fast instead of hanging the readiness endpoint.
/// Connection string: ConnectionStrings:Redis.
/// </summary>
public sealed class RedisHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public const string Name = "redis";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var connectionString = configuration.GetConnectionString("Redis");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return HealthCheckResult.Unhealthy("ConnectionStrings:Redis is not configured.");
        }

        try
        {
            var options = ConfigurationOptions.Parse(connectionString);
            options.ConnectTimeout = (int)Timeout.TotalMilliseconds;
            options.SyncTimeout = (int)Timeout.TotalMilliseconds;
            options.AsyncTimeout = (int)Timeout.TotalMilliseconds;
            options.AbortOnConnectFail = true;
            options.ConnectRetry = 0;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            await using var multiplexer = await ConnectionMultiplexer.ConnectAsync(options)
                .WaitAsync(timeout.Token);
            var latency = await multiplexer.GetDatabase().PingAsync().WaitAsync(timeout.Token);
            return HealthCheckResult.Healthy($"Redis reachable (ping {latency.TotalMilliseconds:F0} ms).");
        }
        catch (Exception ex) when (ex is RedisException or InvalidOperationException
                                       or OperationCanceledException or TimeoutException
                                       or ArgumentException)
        {
            return HealthCheckResult.Unhealthy($"Redis unreachable: {ex.GetType().Name}.");
        }
    }
}
