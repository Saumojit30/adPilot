using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AdPilot.Infrastructure.HealthChecks;

/// <summary>
/// Readiness probe for SQL Server (T0). Opens a connection and runs SELECT 1
/// with a short timeout so an absent database fails fast instead of hanging.
/// The connection string comes from configuration (ConnectionStrings:SqlServer);
/// no credentials are hard-coded or logged.
/// </summary>
public sealed class SqlServerHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public const string Name = "sqlserver";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var connectionString = configuration.GetConnectionString("SqlServer");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return HealthCheckResult.Unhealthy("ConnectionStrings:SqlServer is not configured.");
        }

        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ConnectTimeout = (int)Timeout.TotalSeconds,
            };
            await using var connection = new SqlConnection(builder.ConnectionString);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            await connection.OpenAsync(timeout.Token);
            await using var command = new SqlCommand("SELECT 1", connection);
            await command.ExecuteScalarAsync(timeout.Token);
            return HealthCheckResult.Healthy("SQL Server reachable.");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or OperationCanceledException)
        {
            // Message only: never leak connection details or stack traces to callers.
            return HealthCheckResult.Unhealthy($"SQL Server unreachable: {ex.GetType().Name}.");
        }
    }
}
