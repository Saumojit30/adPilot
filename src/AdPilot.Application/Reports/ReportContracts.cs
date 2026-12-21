using System.Text.Json;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;

namespace AdPilot.Application.Reports;

// T14 contracts (FR-6.3–6.5, design §2–§5): DTOs, the persistence
// door, and the ai-service client seam. Tenant/role/requester never
// appear in request DTOs (T3 rule); the report token never appears
// in any DTO, log, or audit row.

/// <summary>Worker generation knobs; defaults are the approved design.</summary>
public sealed record ReportOptions
{
    /// <summary>Generation loop on/off (Worker only).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Queue poll cadence — user-visible latency (design §3).</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>ai-service base URL (Worker is the sole client).</summary>
    public string AiServiceBaseUrl { get; init; } = "http://localhost:8000";

    /// <summary>
    /// HTTP timeout for /generate: T13's 120s total deadline + margin.
    /// </summary>
    public TimeSpan AiServiceTimeout { get; init; } = TimeSpan.FromSeconds(150);

    /// <summary>Stale Running reclaim threshold (> deadline + margin).</summary>
    public TimeSpan StaleRunningTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Claim attempts before a report fails terminally.</summary>
    public int MaxAttempts { get; init; } = 3;
}

/// <summary>POST body; prompt + range only (decision 5).</summary>
public sealed record QueueReportRequest(string? Prompt, string? From, string? To);

/// <summary>202 shape (api-contract).</summary>
public sealed record QueuedReportResponse(Guid Id, string Status);

/// <summary>One citation: [tc:N] → tool name (api-contract shape).</summary>
public sealed record ReportCitationDto(string ToolCallId, string ToolName);

/// <summary>List row; content omitted (design §2).</summary>
public sealed record ReportListItemDto(
    Guid Id,
    string Status,
    string Prompt,
    DateOnly From,
    DateOnly To,
    Guid RequestedBy,
    string RequestedByName,
    DateTime CreatedUtc,
    DateTime? CompletedUtc);

/// <summary>
/// Detail: content/citations/model when Completed, failure reason +
/// violations when Failed; content is verbatim post-validator text.
/// </summary>
public sealed record ReportDetailDto(
    Guid Id,
    string Status,
    string Prompt,
    DateOnly From,
    DateOnly To,
    Guid RequestedBy,
    string RequestedByName,
    DateTime CreatedUtc,
    DateTime? CompletedUtc,
    string? ContentMarkdown,
    IReadOnlyList<ReportCitationDto> Citations,
    string? ModelName,
    string? PromptVersion,
    string? FailureReason,
    IReadOnlyList<JsonElement> Violations);

/// <summary>One persisted MCP tool call behind the citations (FR-6.4).</summary>
public sealed record ReportToolCallDto(
    string ToolCallId,
    string ToolName,
    JsonElement Arguments,
    int RowCount,
    long LatencyMs,
    string Outcome);

/// <summary>Export payload: stored markdown verbatim + citations.</summary>
public sealed record ReportExport(
    ReportStatus Status,
    string? ContentMarkdown,
    IReadOnlyList<ReportCitationDto> Citations,
    DateOnly From,
    DateOnly To);

/// <summary>One tool call as returned in the T13 envelope, verbatim.</summary>
public sealed record AiToolCallLog(
    int Sequence,
    string ToolName,
    string ArgumentsJson,
    int RowCount,
    long LatencyMs,
    string Outcome);

/// <summary>
/// T13 POST /generate outcome envelope. Completed carries content +
/// citations; Failed carries reason + violations and no content.
/// Citations/violations JSON is persisted verbatim (design §3).
/// </summary>
public sealed record AiGenerateOutcome(
    bool Completed,
    string? ContentMarkdown,
    string? CitationsJson,
    IReadOnlyList<AiToolCallLog> ToolCalls,
    string? ModelName,
    string? PromptVersion,
    string? FailureReason,
    string? ViolationsJson);

/// <summary>What the Worker sends the ai-service; token is bearer-equivalent.</summary>
public sealed record AiGenerateRequest(
    Guid ReportId,
    string Prompt,
    DateOnly From,
    DateOnly To,
    string ReportToken,
    string CorrelationId);

/// <summary>
/// Transport-level ai-service failure (connect/timeout/5xx/malformed):
/// retryable within the attempt bound, unlike a 200 Failed envelope
/// whose validator verdict is terminal (design §3).
/// </summary>
public sealed class AiServiceUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>The Worker-only ai-service client (design §1/§3).</summary>
public interface IAiReportClient
{
    Task<AiGenerateOutcome> GenerateAsync(
        AiGenerateRequest request, CancellationToken ct);
}

/// <summary>
/// Report persistence under the ambient tenant scope (EF filter +
/// RLS backstop). Mutations stage their audit row in the same
/// transaction (fail-closed, T4 decision 4).
/// </summary>
public interface IReportStore
{
    /// <summary>Insert Queued report + report.requested audit, one tx.</summary>
    Task QueueAsync(Report report, AuditEntry audit, CancellationToken ct);

    Task<(IReadOnlyList<ReportListItemDto> Items, int Total)> ListAsync(
        ReportStatus? status, int page, int pageSize, CancellationToken ct);

    /// <summary>Null for unknown AND cross-tenant ids (identical 404).</summary>
    Task<ReportDetailDto?> FindDetailAsync(Guid reportId, CancellationToken ct);

    /// <summary>Null when the report itself is unknown/cross-tenant.</summary>
    Task<IReadOnlyList<ReportToolCallDto>?> ListToolCallsAsync(
        Guid reportId, CancellationToken ct);

    Task<ReportExport?> FindExportAsync(Guid reportId, CancellationToken ct);

    // --- Worker queue (per-org ambient scope) ---

    Task<IReadOnlyList<Guid>> ListOrganizationIdsAsync(CancellationToken ct);

    Task<IReadOnlyList<Guid>> ListQueuedReportIdsAsync(CancellationToken ct);

    /// <summary>
    /// Conditional Queued→Running claim (exactly one winner);
    /// increments Attempts and stamps StartedUtc.
    /// </summary>
    Task<bool> ClaimAsync(Guid reportId, DateTime nowUtc, CancellationToken ct);

    /// <summary>
    /// Stale Running reclaim: back to Queued within the attempt
    /// bound, else Failed generation_timeout + audit. Returns
    /// (requeued, failed) counts.
    /// </summary>
    Task<(int Requeued, int Failed)> ReclaimStaleAsync(
        DateTime nowUtc, TimeSpan timeout, int maxAttempts,
        CancellationToken ct);

    Task<Report?> FindReportAsync(Guid reportId, CancellationToken ct);

    /// <summary>Requester's current role in the ambient org, or null.</summary>
    Task<Role?> FindMembershipRoleAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Atomic terminal persist: report outcome + tool-call rows +
    /// audit in one transaction. False when the report is no longer
    /// Running (a reclaim/another attempt owns it — never overwrite).
    /// </summary>
    Task<bool> PersistOutcomeAsync(
        Guid reportId,
        AiGenerateOutcome outcome,
        DateTime nowUtc,
        AuditEntry audit,
        CancellationToken ct);

    /// <summary>Running→Queued after a retryable transport failure.</summary>
    Task<bool> RequeueAsync(Guid reportId, CancellationToken ct);

    /// <summary>
    /// Terminal failure without an ai-service envelope (removed
    /// requester, attempt bound exhausted) + audit, one transaction.
    /// </summary>
    Task<bool> FailAsync(
        Guid reportId, string failureReason, DateTime nowUtc,
        AuditEntry audit, CancellationToken ct);
}
