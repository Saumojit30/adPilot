using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Application.Ingestion;

// T6 queueing (FR-3.1, design §5): idempotent POST — queueing while a
// run is active returns that run. Window resolution: explicit range,
// else 60-day first backfill ending yesterday (UTC), else incremental
// from last successful ToDate minus the 3-day overlap (decision 2).

/// <summary>Outcome of a queue attempt.</summary>
public sealed record QueueOutcome(SyncRunDto Run, bool Created);

public sealed class SyncQueueService(
    ITenantContext tenant, ISyncStore store, SyncOptions options,
    TimeProvider clock)
{
    /// <summary>
    /// Queues a run for an account in the ambient tenant. Returns null
    /// when the account does not exist in this tenant (identical 404).
    /// <paramref name="actorUserId"/> null = system (scheduled).
    /// </summary>
    public async Task<IdentityResult<QueueOutcome>> QueueAsync(
        Guid adAccountId, DateOnly? from, DateOnly? to,
        Guid? actorUserId, RequestAuditContext audit,
        string trigger, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var account = await store.FindAccountAsync(adAccountId, ct);
        if (account is null)
        {
            return IdentityResult<QueueOutcome>.Failure(
                404, "resource.not_found", "Ad account not found.");
        }

        if (account.Status == AdAccountStatus.Disconnected)
        {
            return IdentityResult<QueueOutcome>.Failure(
                409, "adaccount.not_connected",
                "This ad account is disconnected; reconnect it before syncing.");
        }

        var active = await store.FindActiveRunAsync(adAccountId, ct);
        if (active is not null)
        {
            return IdentityResult<QueueOutcome>.Success(
                new QueueOutcome(SyncRunMapping.ToDto(active), Created: false),
                status: 202);
        }

        var (windowFrom, windowTo) = await ResolveWindowAsync(
            account, from, to, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var run = new SyncRun
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            AdAccountId = adAccountId,
            FromDate = windowFrom,
            ToDate = windowTo,
            Status = SyncRunStatus.Queued,
            StartedUtc = now,
        };
        var auditEntry = AuditEntry.Create(
            organizationId, actorUserId,
            AuditActions.AdAccountSyncRequested, adAccountId.ToString(),
            audit,
            ("syncRunId", run.Id.ToString()),
            ("from", windowFrom.ToString("yyyy-MM-dd")),
            ("to", windowTo.ToString("yyyy-MM-dd")),
            ("trigger", trigger));
        if (!await store.CreateQueuedRunAsync(run, auditEntry, ct))
        {
            // Lost the concurrent-queue race: return the winner's run.
            var winner = await store.FindActiveRunAsync(adAccountId, ct);
            if (winner is not null)
            {
                return IdentityResult<QueueOutcome>.Success(
                    new QueueOutcome(SyncRunMapping.ToDto(winner), Created: false),
                    status: 202);
            }

            throw new InvalidOperationException(
                "Queued run insert was rejected but no active run exists.");
        }

        return IdentityResult<QueueOutcome>.Success(
            new QueueOutcome(SyncRunMapping.ToDto(run), Created: true),
            status: 202);
    }

    private async Task<(DateOnly From, DateOnly To)> ResolveWindowAsync(
        AdAccount account, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (from is not null && to is not null)
        {
            return (from.Value, to.Value);
        }

        var yesterday = DateOnly.FromDateTime(
            clock.GetUtcNow().UtcDateTime).AddDays(-1);
        var lastSuccessTo = await store.LastSuccessfulToDateAsync(account.Id, ct);
        if (account.LastSyncUtc is null || lastSuccessTo is null)
        {
            // First sync: 60-day backfill ending yesterday (design §5).
            return (yesterday.AddDays(-(options.BackfillDays - 1)), yesterday);
        }

        // Incremental with overlap for late/restated platform data
        // (decision 2). Idempotent upsert makes the overlap safe.
        var incrementalFrom = lastSuccessTo.Value.AddDays(-options.OverlapDays);
        return incrementalFrom <= yesterday
            ? (incrementalFrom, yesterday)
            : (yesterday, yesterday);
    }
}

/// <summary>Manual sync endpoint use case (Admin+, decision 3).</summary>
public sealed class QueueSync(
    ITenantContext tenant, SyncQueueService queue)
{
    public Task<IdentityResult<QueueOutcome>> ExecuteAsync(
        Guid adAccountId, QueueSyncRequest request,
        RequestAuditContext audit, CancellationToken ct) =>
        queue.QueueAsync(
            adAccountId, request.From, request.To, tenant.UserId,
            audit, trigger: "manual", ct);
}

/// <summary>Recent sync runs for an account (FR-3.5), newest first.</summary>
public sealed class ListSyncRuns(ISyncStore store)
{
    public async Task<IdentityResult<PagedResponse<SyncRunDto>>> ExecuteAsync(
        Guid adAccountId, int page, int pageSize, CancellationToken ct)
    {
        if (await store.FindAccountAsync(adAccountId, ct) is null)
        {
            return IdentityResult<PagedResponse<SyncRunDto>>.Failure(
                404, "resource.not_found", "Ad account not found.");
        }

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await store.ListRunsAsync(
            adAccountId, page, pageSize, ct);
        return IdentityResult<PagedResponse<SyncRunDto>>.Success(
            new PagedResponse<SyncRunDto>(
                items.Select(SyncRunMapping.ToDto).ToList(),
                page, pageSize, total));
    }
}
