using AdPilot.Application.Connectors;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using FluentValidation;

namespace AdPilot.Application.Ingestion;

// T6 ingestion contracts (FR-3.1–FR-3.5, design §1/§4/§5): options
// carrying the six approved decisions, DTOs, the persistence door the
// executor/queue/scheduler share, and the T7 completion seam.

/// <summary>
/// Sync behaviour knobs; defaults are the approved decisions
/// (overlap 3d, initial+3 retries 2s/8s/30s, RetryAfter cap 2min,
/// raw retention 30d, due after 24h) as amended 2026-12-21: the
/// due-check tick is 1 minute, not hourly — discovery is a cheap
/// org/account query and the due rule is unchanged, so a newly
/// connected/seeded account gets its first sync within ~1 minute
/// instead of waiting out an hourly sleep (CI 50715364178).
/// </summary>
public sealed record SyncOptions
{
    public bool Enabled { get; init; } = true;
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromMinutes(1);
    public int BackfillDays { get; init; } = 60;
    public int OverlapDays { get; init; } = 3;
    public TimeSpan DueAfter { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan StaleRunningTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public int RawRetentionDays { get; init; } = 30;
    public int MaxRetries { get; init; } = 3;
    public IReadOnlyList<TimeSpan> RetryBackoffs { get; init; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30)];
    public TimeSpan RetryAfterCap { get; init; } = TimeSpan.FromMinutes(2);
    public int PageSize { get; init; } = 100;
}

/// <summary>Sync run read shape (FR-3.5); no credential material.</summary>
public sealed record SyncRunDto(
    Guid Id,
    Guid AdAccountId,
    DateOnly FromDate,
    DateOnly ToDate,
    string Status,
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    int RowsUpserted,
    string? Error);

public static class SyncRunMapping
{
    public static SyncRunDto ToDto(SyncRun run) => new(
        run.Id, run.AdAccountId, run.FromDate, run.ToDate,
        run.Status.ToString(), run.StartedUtc, run.FinishedUtc,
        run.RowsUpserted, run.Error);
}

/// <summary>
/// Manual sync body (design §5): both dates or neither (neither =
/// backfill/incremental resolution), inclusive, ≤366 days. Tenant
/// never in body (T3 rule).
/// </summary>
public sealed record QueueSyncRequest(DateOnly? From, DateOnly? To);

public sealed class QueueSyncRequestValidator
    : AbstractValidator<QueueSyncRequest>
{
    public QueueSyncRequestValidator()
    {
        RuleFor(r => r)
            .Must(r => (r.From is null) == (r.To is null))
            .WithMessage("Provide both from and to, or neither.");
        RuleFor(r => r)
            .Must(r => r.From is null || r.To is null || r.From <= r.To)
            .WithMessage("from must not be after to.");
        RuleFor(r => r)
            .Must(r => r.From is null || r.To is null
                       || r.To.Value.DayNumber - r.From.Value.DayNumber + 1 <= 366)
            .WithMessage("Sync window must not exceed 366 days.");
    }
}

/// <summary>Canonical row plus its stamped FX rate, ready to upsert.</summary>
public sealed record StampedMetric(CanonicalMetric Metric, decimal FxRate);

/// <summary>
/// T7 seam (design §7): cache invalidation + anomaly queueing wire in
/// here after a successful sync, without touching the pipeline. V1
/// implementation is a no-op. Hook failure never fails a committed
/// sync.
/// </summary>
public interface ISyncCompletionHook
{
    Task OnSyncSucceededAsync(
        Guid organizationId, Guid adAccountId, Guid syncRunId,
        CancellationToken ct);
}

public sealed class NoOpSyncCompletionHook : ISyncCompletionHook
{
    public Task OnSyncSucceededAsync(
        Guid organizationId, Guid adAccountId, Guid syncRunId,
        CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Ingestion persistence under the ambient tenant scope (one org at a
/// time; scheduler opens the scope before resolving). Mutations that
/// carry an audit entry stage it in the same transaction
/// (fail-closed, T4 decision 4). The only cross-tenant read is
/// organization ids for the scheduler loop (Organization is the
/// tenant, not RLS-protected; design §5).
/// </summary>
public interface ISyncStore
{
    Task<IReadOnlyList<Guid>> ListOrganizationIdsAsync(CancellationToken ct);

    /// <summary>Account in the ambient tenant, or null (identical 404).</summary>
    Task<AdAccount?> FindAccountAsync(Guid adAccountId, CancellationToken ct);

    Task<IReadOnlyList<AdAccount>> ListAccountsAsync(CancellationToken ct);

    Task<string?> GetReportingCurrencyAsync(
        Guid organizationId, CancellationToken ct);

    /// <summary>Active (Queued/Running) run for the account, if any.</summary>
    Task<SyncRun?> FindActiveRunAsync(Guid adAccountId, CancellationToken ct);

    /// <summary>
    /// Inserts a Queued run + staged audit in one save. False when
    /// UX_SyncRun_ActivePerAccount rejects a concurrent queue.
    /// </summary>
    Task<bool> CreateQueuedRunAsync(
        SyncRun run, AuditEntry audit, CancellationToken ct);

    Task<(IReadOnlyList<SyncRun> Items, int Total)> ListRunsAsync(
        Guid adAccountId, int page, int pageSize, CancellationToken ct);

    /// <summary>ToDate of the last successful run, for overlap windows.</summary>
    Task<DateOnly?> LastSuccessfulToDateAsync(
        Guid adAccountId, CancellationToken ct);

    /// <summary>Queued run ids in the ambient tenant, oldest first.</summary>
    Task<IReadOnlyList<Guid>> ListQueuedRunIdsAsync(CancellationToken ct);

    Task<SyncRun?> FindRunAsync(Guid syncRunId, CancellationToken ct);

    /// <summary>
    /// Conditional Queued → Running claim (design §5). False when
    /// another worker claimed it or it is no longer queued.
    /// </summary>
    Task<bool> ClaimRunAsync(Guid syncRunId, DateTime nowUtc, CancellationToken ct);

    /// <summary>
    /// Reclaims Running runs past the stale timeout: Failed
    /// "worker interrupted", account health + audit, one save.
    /// Returns how many were reclaimed.
    /// </summary>
    Task<int> ReclaimStaleRunsAsync(
        DateTime nowUtc, TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// Campaign upsert by external id (design §2/§4): insert new,
    /// overwrite name/status/budget; absent campaigns kept. Returns
    /// external id → campaign id for every listed campaign.
    /// </summary>
    Task<IReadOnlyDictionary<string, Guid>> UpsertCampaignsAsync(
        AdAccount account, IReadOnlyList<ChannelCampaign> campaigns,
        CancellationToken ct);

    /// <summary>Existing campaign external id → id map for an account.</summary>
    Task<IReadOnlyDictionary<string, Guid>> GetCampaignIdsAsync(
        Guid adAccountId, CancellationToken ct);

    /// <summary>
    /// Persists one fetched page's raw payloads before normalization,
    /// in its own save, so a normalizer bug is replayable (design §1).
    /// </summary>
    Task SaveRawPageAsync(
        Guid syncRunId, IReadOnlyList<RawDailyMetric> page,
        DateTime receivedUtc, CancellationToken ct);

    /// <summary>Stored raw rows for a run, in received order (replay).</summary>
    Task<IReadOnlyList<RawDailyMetric>> LoadRawRowsAsync(
        Guid syncRunId, CancellationToken ct);

    /// <summary>
    /// The one-transaction landing (design §4): metric upsert on the
    /// natural key + SyncRun success + account health + audit, one
    /// SaveChanges. Returns rows upserted.
    /// </summary>
    Task<int> CompleteRunSuccessAsync(
        SyncRun run, AdAccount account,
        IReadOnlyList<StampedMetric> rows,
        IReadOnlyDictionary<string, Guid> campaignIds,
        AuditEntry audit, DateTime finishedUtc, CancellationToken ct);

    /// <summary>
    /// Run Failed + account lastError (+ Status Error when
    /// <paramref name="markAccountError"/>) + audit, one save.
    /// lastSyncUtc is never touched here (last success only).
    /// </summary>
    Task FailRunAsync(
        SyncRun run, AdAccount account, string error,
        bool markAccountError, AuditEntry audit, DateTime finishedUtc,
        CancellationToken ct);

    /// <summary>Deletes raw payloads older than the cutoff (decision 5).</summary>
    Task<int> PurgeRawAsync(DateTime cutoffUtc, CancellationToken ct);
}
