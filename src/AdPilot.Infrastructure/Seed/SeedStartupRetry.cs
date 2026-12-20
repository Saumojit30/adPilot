using AdPilot.Application.Seed;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AdPilot.Infrastructure.Seed;

// Bugfix (CI run 50667019942): seed-on-startup was fatal and
// uncaught while startup migrations swallow failures. On a first
// boot under load, migrations can time out/fail transiently, the
// seeder then throws on the missing schema, and the Api exits
// before app.Run — readiness never answers. The seeder is
// idempotent by natural keys, so bounded retry is safe; before
// each retry migrations are re-applied so the missing-schema case
// self-heals. Exhausting retries still fails loudly: seed was
// explicitly enabled, so serving unseeded would be a silent lie.

/// <summary>
/// Bounded retry for explicit seed-on-startup against transient
/// SQL failures (missing schema after a failed/timed-out startup
/// migration, connection not yet accepting, deadlock).
/// </summary>
public static class SeedStartupRetry
{
    public const int MaxAttempts = 12;

    public static readonly TimeSpan DefaultDelay = TimeSpan.FromSeconds(5);

    /// <param name="seed">
    /// One seed attempt. Callers should resolve a fresh scope /
    /// DbContext per attempt so a failed attempt's change tracker
    /// cannot pollute the retry.
    /// </param>
    /// <param name="reapplyMigrations">
    /// Re-applies startup migrations; invoked after each failed
    /// attempt, before the next retry.
    /// </param>
    /// <param name="delay">Delay between attempts (tests pass zero).</param>
    public static async Task<SeedReport> RunAsync(
        Func<CancellationToken, Task<SeedReport>> seed,
        Func<CancellationToken, Task> reapplyMigrations,
        ILogger logger,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
    {
        var retryDelay = delay ?? DefaultDelay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await seed(cancellationToken);
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                if (attempt >= MaxAttempts)
                {
                    logger.LogError(
                        ex,
                        "Seed-on-startup failed after {Attempts} attempts; " +
                        "failing startup rather than serving unseeded.",
                        attempt);
                    throw;
                }

                logger.LogWarning(
                    ex,
                    "Seed-on-startup attempt {Attempt}/{MaxAttempts} failed " +
                    "({Reason}); re-applying migrations and retrying.",
                    attempt, MaxAttempts, ex.Message);
                if (retryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelay, cancellationToken);
                }

                await reapplyMigrations(cancellationToken);
            }
        }
    }

    /// <summary>
    /// Transient = SQL Server / EF update failure anywhere in the
    /// chain (missing table, connection refused/reset, deadlock,
    /// timeout). Guard refusals and programming errors are not
    /// retried — they would fail identically every attempt.
    /// </summary>
    public static bool IsTransient(Exception exception)
    {
        for (Exception? current = exception;
             current is not null;
             current = current.InnerException)
        {
            if (current is SqlException or DbUpdateException)
            {
                return true;
            }
        }

        return false;
    }
}
