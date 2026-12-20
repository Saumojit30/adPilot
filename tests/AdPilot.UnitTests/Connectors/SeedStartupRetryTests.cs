using AdPilot.Application.Seed;
using AdPilot.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdPilot.UnitTests.Connectors;

/// <summary>
/// Regression (CI run 50667019942): seed-on-startup must survive a
/// transient SQL failure (missing schema after a timed-out first-
/// boot migration) by re-applying migrations and retrying, and
/// must fail loudly — never silently serve unseeded — when the
/// failure persists. Non-transient failures are not retried.
/// </summary>
public sealed class SeedStartupRetryTests
{
    private static readonly SeedReport Report =
        new(3, 0, 4, 0, 4, 0, 6, 0);

    private static DbUpdateException TransientFailure() =>
        new("Invalid object name 'dbo.AppUser'.",
            new InvalidOperationException("missing schema"));

    [Fact]
    public async Task Transient_failures_retry_with_migration_reapply_then_succeed()
    {
        var attempts = 0;
        var reapplies = 0;

        var report = await SeedStartupRetry.RunAsync(
            _ =>
            {
                attempts++;
                return attempts < 3
                    ? Task.FromException<SeedReport>(TransientFailure())
                    : Task.FromResult(Report);
            },
            _ =>
            {
                reapplies++;
                return Task.CompletedTask;
            },
            NullLogger.Instance,
            delay: TimeSpan.Zero,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Report, report);
        Assert.Equal(3, attempts);
        // Migrations re-applied before each retry, not after success.
        Assert.Equal(2, reapplies);
    }

    [Fact]
    public async Task Exhausting_retries_throws_instead_of_serving_unseeded()
    {
        var attempts = 0;
        var reapplies = 0;

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            SeedStartupRetry.RunAsync(
                _ =>
                {
                    attempts++;
                    return Task.FromException<SeedReport>(TransientFailure());
                },
                _ =>
                {
                    reapplies++;
                    return Task.CompletedTask;
                },
                NullLogger.Instance,
                delay: TimeSpan.Zero,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(SeedStartupRetry.MaxAttempts, attempts);
        Assert.Equal(SeedStartupRetry.MaxAttempts - 1, reapplies);
    }

    [Fact]
    public async Task Non_transient_failure_is_not_retried()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SeedStartupRetry.RunAsync(
                _ =>
                {
                    attempts++;
                    return Task.FromException<SeedReport>(
                        new InvalidOperationException(
                            "Refusing to seed demo data outside Development."));
                },
                _ => Task.CompletedTask,
                NullLogger.Instance,
                delay: TimeSpan.Zero,
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, attempts);
    }
}
