using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;

namespace AdPilot.Application.Anomalies;

// T10 contracts (FR-5.1–5.3, design §4–§6): options, DTOs with
// decimal-string observed/expected/score (api-contract example),
// the persistence door, and the evaluator seam the sync-completion
// hook and Worker sweep share.

/// <summary>Detector trigger knobs; defaults are the approved decisions.</summary>
public sealed record AnomalyOptions
{
    /// <summary>Worker safety-net sweep on/off (design §4).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Sweep re-evaluates this many trailing days per org.</summary>
    public int SweepDays { get; init; } = 7;

    /// <summary>
    /// Minimum interval between safety-net sweeps (default hourly,
    /// design §4). Decoupled from the 1-minute sync due-check tick
    /// (2026-12-21): the sweep re-evaluates 7 days per org, so it
    /// must not ride every tick.
    /// </summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>One alert as the API returns it; decimals are strings.</summary>
public sealed record AnomalyDto(
    Guid Id,
    Guid CampaignId,
    string CampaignName,
    string Channel,
    string Metric,
    DateOnly MetricDate,
    string Observed,
    string Expected,
    string Score,
    string Severity,
    string Status,
    string Explanation,
    DateTime? SnoozedUntilUtc,
    Guid? ResolvedBy,
    DateTime? ResolvedUtc);

/// <summary>List query; tenant never in it (T3 rule).</summary>
public sealed record AnomalyListQuery(
    AnomalyStatus? Status,
    Severity? Severity,
    DateOnly? From,
    DateOnly? To,
    Guid? CampaignId,
    int Page,
    int PageSize);

/// <summary>Snooze body; tenant never in body (T3 rule).</summary>
public sealed record SnoozeAnomalyRequest(DateTime? SnoozeUntilUtc);

public enum AnomalyMutationOutcome
{
    Done,
    NotFound,
    AlreadyDismissed,
}

/// <summary>Evaluation counts for logging/tests.</summary>
public sealed record AnomalyEvaluationReport(
    int Campaigns, int Created, int Updated, int AutoResolved);

/// <summary>
/// Post-sync + sweep evaluation (design §4). Runs inside the ambient
/// per-org tenant scope; failure is the caller's to isolate — it
/// never fails a committed sync.
/// </summary>
public interface IAnomalyEvaluator
{
    /// <summary>
    /// Evaluates all campaigns of one account over
    /// [from, min(to + 14d, latest metric date)] (baseline shadow).
    /// </summary>
    Task<AnomalyEvaluationReport> EvaluateAccountAsync(
        Guid organizationId, Guid adAccountId,
        DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>
    /// Sweep: trailing <paramref name="days"/> days for the ambient
    /// org, plus snooze-expiry materialization (design §4/§6).
    /// </summary>
    Task<AnomalyEvaluationReport> SweepOrganizationAsync(
        int days, CancellationToken ct);
}

/// <summary>
/// Anomaly persistence under the ambient tenant scope. Mutations
/// stage their audit row in the same transaction (fail-closed,
/// T4 decision 4).
/// </summary>
public interface IAnomalyStore
{
    Task<(IReadOnlyList<AnomalyDto> Items, int Total)> ListAsync(
        AnomalyListQuery query, DateTime nowUtc, CancellationToken ct);

    /// <summary>
    /// Acknowledge/snooze/dismiss state machine (design §6):
    /// idempotent repeats, Dismissed ack/snooze is AlreadyDismissed,
    /// unknown/cross-tenant id is NotFound (identical 404).
    /// </summary>
    Task<(AnomalyMutationOutcome Outcome, AnomalyDto? Anomaly)>
        TransitionAsync(
            Guid anomalyId,
            AnomalyStatus target,
            DateTime? snoozedUntilUtc,
            Guid actorUserId,
            DateTime nowUtc,
            AuditEntry audit,
            CancellationToken ct);
}
