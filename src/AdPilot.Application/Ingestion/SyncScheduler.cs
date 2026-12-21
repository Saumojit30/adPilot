using AdPilot.Application.Anomalies;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AdPilot.Application.Ingestion;

// T6 scheduler (FR-3.1, NFR-7, decision 6): one tick loops
// organizations, opening a per-org tenant scope + fresh DI scope per
// org (T3 job shape), reclaims stale runs, queues due scheduled
// syncs, executes queued runs sequentially, purges raw payloads past
// retention. One account/org failure never blocks the rest (US-3).
// The Worker host owns the timer (1-minute due-check tick since
// 2026-12-21, decision 6 as amended); this class is one tick,
// directly testable. The T10 anomaly sweep is decoupled from the
// tick cadence: it runs at most once per AnomalyOptions
// .SweepInterval (hourly), tracked here on the singleton.

public sealed record SyncTickReport(
    int Organizations, int Queued, int Succeeded, int Failed,
    int Reclaimed, int RawPurged, int AnomaliesCreated = 0,
    bool AnomalySweepRan = false);

public sealed class SyncScheduler(
    IServiceScopeFactory scopeFactory,
    ITenantScope tenantScope,
    SyncOptions options,
    TimeProvider clock,
    AnomalyOptions? anomalyOptions = null,
    ILogger<SyncScheduler>? logger = null)
{
    private readonly object _sweepGate = new();
    private DateTime? _lastSweepUtc;

    public async Task<SyncTickReport> RunTickAsync(CancellationToken ct)
    {
        // Decide sweep cadence once per tick, before the org loop:
        // first tick sweeps, later ticks sweep only once the
        // interval has elapsed. Marked when due even if an org's
        // sweep fails — that org retries next interval, exactly
        // the pre-decoupling hourly behaviour, and per-org failure
        // isolation below is unchanged.
        var anomaly = anomalyOptions ?? new AnomalyOptions();
        var sweepDue = false;
        if (anomaly.Enabled)
        {
            var tickNow = clock.GetUtcNow().UtcDateTime;
            lock (_sweepGate)
            {
                sweepDue = _lastSweepUtc is null
                    || tickNow - _lastSweepUtc.Value >= anomaly.SweepInterval;
                if (sweepDue)
                {
                    _lastSweepUtc = tickNow;
                }
            }
        }

        IReadOnlyList<Guid> organizationIds;
        using (var scope = scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISyncStore>();
            organizationIds = await store.ListOrganizationIdsAsync(ct);
        }

        var queued = 0;
        var succeeded = 0;
        var failed = 0;
        var reclaimed = 0;
        var purged = 0;
        var anomaliesCreated = 0;

        foreach (var organizationId in organizationIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var tenant = tenantScope.BeginOrganization(organizationId);
                using var scope = scopeFactory.CreateScope();
                var services = scope.ServiceProvider;
                var store = services.GetRequiredService<ISyncStore>();
                var queue = services.GetRequiredService<SyncQueueService>();
                var executor = services.GetRequiredService<SyncExecutor>();
                var now = clock.GetUtcNow().UtcDateTime;

                reclaimed += await store.ReclaimStaleRunsAsync(
                    now, options.StaleRunningTimeout, ct);

                if (options.Enabled)
                {
                    foreach (var account in await store.ListAccountsAsync(ct))
                    {
                        if (!IsDue(account, now))
                        {
                            continue;
                        }

                        var result = await queue.QueueAsync(
                            account.Id, null, null, actorUserId: null,
                            RequestAuditContext.None, trigger: "scheduled",
                            ct);
                        if (result.IsSuccess && result.Value!.Created)
                        {
                            queued++;
                        }
                    }
                }

                foreach (var runId in await store.ListQueuedRunIdsAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var result = await executor.ExecuteRunAsync(runId, ct);
                        switch (result.Outcome)
                        {
                            case SyncExecutionOutcome.Succeeded:
                                succeeded++;
                                break;
                            case SyncExecutionOutcome.Failed:
                                failed++;
                                break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Executor records ordinary failures itself; an
                        // escape here is infrastructure (DB down etc.).
                        // Isolate it: other accounts/orgs still proceed,
                        // the run stays for stale reclaim. Log it: a
                        // count-only swallow hid the CI sync poisoning
                        // (2026-12-21) for two runs.
                        logger?.LogError(
                            ex,
                            "Sync run {SyncRunId} escaped the executor " +
                            "for organization {OrganizationId}.",
                            runId, organizationId);
                        failed++;
                    }
                }

                purged += await store.PurgeRawAsync(
                    now.AddDays(-options.RawRetentionDays), ct);

                // T10 safety-net sweep (design §4): re-evaluate the
                // trailing days so a failed post-sync hook self-heals;
                // dedupe makes overlap idempotent. Isolated: a sweep
                // failure never fails the sync tick for other orgs.
                if (sweepDue)
                {
                    try
                    {
                        var evaluator = services
                            .GetRequiredService<IAnomalyEvaluator>();
                        var report = await evaluator.SweepOrganizationAsync(
                            anomaly.SweepDays, ct);
                        anomaliesCreated += report.Created;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError(
                            ex,
                            "Anomaly sweep failed for organization " +
                            "{OrganizationId}.",
                            organizationId);
                        failed++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One org's failure never blocks the rest (US-3),
                // but never silently (CI sync poisoning, 2026-12-21).
                logger?.LogError(
                    ex,
                    "Sync tick failed for organization " +
                    "{OrganizationId}.",
                    organizationId);
                failed++;
            }
        }

        return new SyncTickReport(
            organizationIds.Count, queued, succeeded, failed,
            reclaimed, purged, anomaliesCreated, sweepDue);
    }

    /// <summary>
    /// Due = connected (Error skipped: no retry storm against a dead
    /// credential; Disconnected has no credential) and never synced
    /// or last success older than DueAfter (decision 6).
    /// </summary>
    private bool IsDue(AdAccount account, DateTime nowUtc) =>
        account.Status == AdAccountStatus.Connected
        && (account.LastSyncUtc is null
            || account.LastSyncUtc.Value <= nowUtc - options.DueAfter);
}
