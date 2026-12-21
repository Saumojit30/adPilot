namespace AdPilot.Domain;

// Entities for every table in data-model.md "Tables by area" (T1).
// Plain POCOs: Domain has no package references, so all mapping lives in
// Infrastructure. Ids are GUIDs except DailyCampaignMetric (bigint identity).
// Only additive measures are stored; CTR/CPC/CPA/ROAS are computed at query
// time from summed values.

/// <summary>The tenant itself.</summary>
public sealed class Organization
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ReportingCurrency { get; set; } = string.Empty;
    public Sensitivity Sensitivity { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>A person; can belong to many organizations. Not tenant-owned.</summary>
public sealed class AppUser
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// User-to-organization membership with a role. Bridge entity with
/// dual-predicate RLS (see <see cref="IBridgeTenantOwned"/>, ADR-009);
/// composite PK (UserId, OrganizationId).
/// </summary>
public sealed class Membership : IBridgeTenantOwned
{
    public Guid UserId { get; set; }
    public Guid OrganizationId { get; set; }
    public Role Role { get; set; }

    public AppUser? User { get; set; }
    public Organization? Organization { get; set; }
}

/// <summary>Email invitation to join an organization (FR-1.3).</summary>
public sealed class Invitation : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public Role Role { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTime ExpiresUtc { get; set; }
    public DateTime? AcceptedUtc { get; set; }
    public DateTime? RevokedUtc { get; set; }
    public Guid? InvitedByUserId { get; set; }

    public Organization? Organization { get; set; }
}

/// <summary>
/// Non-tenant lookup from invitation token hash to invitation/organization
/// (T4 design §7). Invitation is org-only RLS, so the accept path cannot
/// find the row before it knows the organization; this index contains
/// hashes only — no email, no role — and is written/invalidated in the
/// same transactions as the invitation itself. Like RefreshToken, it is
/// deliberately not tenant-owned.
/// </summary>
public sealed class InvitationTokenIndex
{
    public string TokenHash { get; set; } = string.Empty;
    public Guid InvitationId { get; set; }
    public Guid OrganizationId { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

/// <summary>
/// Rotating refresh token, stored hashed; ReplacedById forms the rotation
/// chain used for reuse detection (ADR-005). Not tenant-owned.
/// </summary>
public sealed class RefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTime ExpiresUtc { get; set; }
    public DateTime? RevokedUtc { get; set; }
    public Guid? ReplacedById { get; set; }

    /// <summary>
    /// Active organization recorded on the chain (T4 decision 5), set at
    /// login/switch/accept/org-create and carried through rotation.
    /// Null for zero-membership logins. Plain nullable column, no tenant
    /// FK: RefreshToken stays non-tenant; membership is re-validated on
    /// refresh instead.
    /// </summary>
    public Guid? OrganizationId { get; set; }

    public AppUser? User { get; set; }
    public RefreshToken? ReplacedBy { get; set; }
}

/// <summary>Append-only audit trail (FR-1.6); app login gets INSERT+SELECT only.</summary>
public sealed class AuditLog : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid? UserId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? DetailJson { get; set; }
    public string? CorrelationId { get; set; }
    public DateTime CreatedUtc { get; set; }

    public Organization? Organization { get; set; }
    public AppUser? User { get; set; }
}

/// <summary>
/// A connected ad-platform account (FR-2.1). EncryptedCredential is never
/// selected into DTOs or logged.
/// </summary>
public sealed class AdAccount : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Channel Channel { get; set; }
    public string ExternalAccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string EncryptedCredential { get; set; } = string.Empty;
    public AdAccountStatus Status { get; set; }
    public DateTime? LastSyncUtc { get; set; }
    public string? LastError { get; set; }

    public Organization? Organization { get; set; }
}

/// <summary>One ingestion run for an ad account and date range (FR-3.1).</summary>
public sealed class SyncRun : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid AdAccountId { get; set; }
    public DateOnly FromDate { get; set; }
    public DateOnly ToDate { get; set; }
    public SyncRunStatus Status { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public int RowsUpserted { get; set; }
    public string? Error { get; set; }

    public AdAccount? AdAccount { get; set; }
}

/// <summary>Raw connector payload, kept 30 days for replay (architecture.md section 4).</summary>
public sealed class RawIngestion : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid SyncRunId { get; set; }
    public string PayloadJson { get; set; } = string.Empty;
    public DateTime ReceivedUtc { get; set; }

    public SyncRun? SyncRun { get; set; }
}

/// <summary>A campaign on one channel, upserted by external id.</summary>
public sealed class Campaign : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid AdAccountId { get; set; }
    public Channel Channel { get; set; }
    public string ExternalCampaignId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public CampaignStatus Status { get; set; }
    public decimal? DailyBudget { get; set; }

    public AdAccount? AdAccount { get; set; }
}

/// <summary>
/// One campaign-day of normalized metrics. Unique on
/// (OrganizationId, CampaignId, MetricDate) — the idempotency key (FR-3.3).
/// </summary>
public sealed class DailyCampaignMetric : ITenantOwned
{
    public long Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid CampaignId { get; set; }
    public DateOnly MetricDate { get; set; }
    public decimal Spend { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal FxRate { get; set; } = 1m;
    public long Impressions { get; set; }
    public long Clicks { get; set; }
    public decimal Conversions { get; set; }
    public decimal ConversionValue { get; set; }
    public Guid? SyncRunId { get; set; }
    public DateTime LoadedUtc { get; set; }

    public Campaign? Campaign { get; set; }
    public SyncRun? SyncRun { get; set; }
}

/// <summary>A detected anomaly with plain-language explanation (FR-5.2).</summary>
public sealed class Anomaly : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid CampaignId { get; set; }
    public MetricName MetricName { get; set; }
    public DateOnly MetricDate { get; set; }
    public decimal Observed { get; set; }
    public decimal Expected { get; set; }
    public decimal Score { get; set; }
    public Severity Severity { get; set; }
    public AnomalyStatus Status { get; set; }
    public string Explanation { get; set; } = string.Empty;
    public Guid? ResolvedBy { get; set; }
    public DateTime? ResolvedUtc { get; set; }

    /// <summary>T10: snooze expiry; expired snoozes read as Open.</summary>
    public DateTime? SnoozedUntilUtc { get; set; }

    public Campaign? Campaign { get; set; }
    public AppUser? Resolver { get; set; }
}

/// <summary>Total budget for a period (FR-7.1); one active plan per period.</summary>
public sealed class BudgetPlan : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public decimal TotalBudget { get; set; }

    public Organization? Organization { get; set; }
}

/// <summary>Optional per-channel min/max within a budget plan (FR-7.1).</summary>
public sealed class BudgetChannelLimit : ITenantOwned
{
    public Guid PlanId { get; set; }
    public Guid OrganizationId { get; set; }
    public Channel Channel { get; set; }
    public decimal? MinAmount { get; set; }
    public decimal? MaxAmount { get; set; }

    public BudgetPlan? Plan { get; set; }
}

/// <summary>A suggested budget reallocation; never auto-applied (FR-7.2/7.3).</summary>
public sealed class Recommendation : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid PlanId { get; set; }
    public Channel FromChannel { get; set; }
    public Channel ToChannel { get; set; }
    public decimal Amount { get; set; }
    public decimal ExpectedImpactLow { get; set; }
    public decimal ExpectedImpactHigh { get; set; }
    public string Reason { get; set; } = string.Empty;
    public RecommendationStatus Status { get; set; }
    public Guid? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }

    public BudgetPlan? Plan { get; set; }
    public AppUser? Decider { get; set; }
}

/// <summary>An AI-generated report and its provenance (FR-6.3/6.5).</summary>
public sealed class Report : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid RequestedBy { get; set; }
    public string Prompt { get; set; } = string.Empty;
    public DateOnly FromDate { get; set; }
    public DateOnly ToDate { get; set; }
    public ReportStatus Status { get; set; }
    public string? ContentMarkdown { get; set; }
    public string? ModelName { get; set; }
    public string? PromptVersion { get; set; }
    // T14: terminal failure evidence + citations verbatim from the
    // T13 envelope (JSON arrays), claim bookkeeping for the Worker
    // queue (attempt bound + stale-Running reclaim).
    public string? FailureReason { get; set; }
    public string? ViolationsJson { get; set; }
    public string? CitationsJson { get; set; }
    public int Attempts { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }

    public Organization? Organization { get; set; }
    public AppUser? Requester { get; set; }
}

/// <summary>One MCP tool call behind a report; source for citations (FR-6.4/6.6).</summary>
public sealed class ReportToolCall : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid ReportId { get; set; }
    // T14: per-report sequence = the toolCallId citation key;
    // outcome success/denied/error per the T13 tool-call log.
    public int Sequence { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string ArgumentsJson { get; set; } = string.Empty;
    public string ResultHash { get; set; } = string.Empty;
    public int RowCount { get; set; }
    public long LatencyMs { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }

    public Report? Report { get; set; }
}

/// <summary>
/// A saved budget-reallocation scenario (T16): immutable server-computed
/// snapshot (allocations/baseline/projection/warnings as decimal-string
/// JSON) plus an accept/reject decision. Accepting records a decision
/// only — no budget is applied to any channel (FR-7.3).
/// </summary>
public sealed class BudgetSimulationScenario : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid CreatedBy { get; set; }
    public string Name { get; set; } = string.Empty;
    public int WindowDays { get; set; }
    public DateOnly FromDate { get; set; }
    public DateOnly ToDate { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal TotalDailyBudget { get; set; }
    public BudgetSimulationMode Mode { get; set; }
    public string ModelVersion { get; set; } = string.Empty;
    public string AllocationsJson { get; set; } = string.Empty;
    public string BaselineJson { get; set; } = string.Empty;
    public string ProjectedJson { get; set; } = string.Empty;
    public string WarningsJson { get; set; } = string.Empty;
    public BudgetSimulationScenarioStatus Status { get; set; }
    public Guid? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }
    public DateTime CreatedUtc { get; set; }

    public Organization? Organization { get; set; }
    public AppUser? Creator { get; set; }
    public AppUser? Decider { get; set; }
}
