using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;

namespace AdPilot.Application.Simulations;

// T16 contracts (FR-7.2/7.3, design §2–§7): DTOs with decimal-string
// money everywhere, the history/cache/ai-service/scenario doors.
// Tenant/actor never appear in request DTOs (T3 rule); the ai-service
// payload carries no tenant identifier; the service token never
// appears in any DTO, log, or audit row.

public static class SimulationModel
{
    public const string Version = "sim-v1";
    public static readonly int[] AllowedWindowDays = [30, 60, 90];
}

/// <summary>Simulator knobs; defaults are the approved design.</summary>
public sealed record SimulationOptions
{
    /// <summary>ai-service base URL (Api simulator client only).</summary>
    public string AiServiceBaseUrl { get; init; } = "http://localhost:8000";

    /// <summary>
    /// Dedicated service token for /internal/simulations/* (decision
    /// 2). Empty outside Development fails fast at registration.
    /// </summary>
    public string ServiceToken { get; init; } = string.Empty;

    /// <summary>Per-call timeout Api → ai-service (design §9).</summary>
    public TimeSpan AiServiceTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Parsed, shape-validated projection input (controller door).</summary>
public sealed record ProjectInput(
    int WindowDays,
    decimal TotalDailyBudget,
    string Mode,
    IReadOnlyDictionary<string, decimal>? Allocations);

/// <summary>Save-scenario input; projection is recomputed server-side.</summary>
public sealed record SaveScenarioInput(string Name, ProjectInput Project);

public sealed record SimulationModelSummaryDto(
    string ModelType,
    string? Exponent,
    string? R2,
    int UsableDays,
    int ExcludedDays);

public sealed record BaselineChannelDto(
    string Channel,
    string CurrentDailySpend,
    string CurrentDailyRevenue,
    string CurrentDailyConversions,
    string? CurrentRoas,
    string RecommendedMinDailySpend,
    string RecommendedMaxDailySpend,
    string HardMaxDailySpend,
    string HistoricalMaxDailySpend,
    int DataDays,
    int NonZeroSpendDays,
    string Coverage,
    string Confidence,
    SimulationModelSummaryDto Model,
    IReadOnlyList<string> Warnings);

public sealed record BaselineDto(
    int WindowDays,
    string From,
    string To,
    string Currency,
    string AsOfUtc,
    string? LastSyncUtc,
    bool IsStale,
    string ModelVersion,
    string TotalDailyBudget,
    IReadOnlyList<BaselineChannelDto> Channels,
    IReadOnlyList<string> Warnings);

public sealed record SimulationTotalsDto(
    string DailySpend,
    string DailyRevenue,
    string DailyConversions,
    string? BlendedRoas);

public sealed record ProjectedTotalsDto(
    string DailySpend,
    string DailyRevenue,
    string DailyConversions,
    string? BlendedRoas,
    string ImpactLowDailyRevenue,
    string ImpactHighDailyRevenue);

public sealed record SimulationDeltaDto(
    string DailyRevenue,
    string? DailyRevenuePct,
    string? BlendedRoas);

public sealed record ProjectChannelDto(
    string Channel,
    string DailySpend,
    string ProjectedRevenue,
    string ProjectedConversions,
    string? MarginalRoas,
    string Confidence,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Warnings);

public sealed record ProjectDto(
    int WindowDays,
    string From,
    string To,
    string Currency,
    string ModelVersion,
    string Mode,
    string TotalDailyBudget,
    SimulationTotalsDto Baseline,
    // Curve-projected totals at the current allocation. Delta is
    // measured against this (same model both sides), not against
    // actual baseline revenue — otherwise fit error masquerades as
    // allocation loss. Baseline actuals stay displayed as-is.
    SimulationTotalsDto ModelBaseline,
    ProjectedTotalsDto Projected,
    SimulationDeltaDto Delta,
    IReadOnlyList<ProjectChannelDto> Channels,
    IReadOnlyList<string> Warnings);

public sealed record ScenarioListItemDto(
    Guid Id,
    string Name,
    string Status,
    string Mode,
    int WindowDays,
    string From,
    string To,
    string Currency,
    string TotalDailyBudget,
    Guid CreatedBy,
    string CreatedByName,
    DateTime CreatedUtc,
    Guid? DecidedBy,
    DateTime? DecidedUtc);

public sealed record ScenarioDetailDto(
    Guid Id,
    string Name,
    string Status,
    string Mode,
    int WindowDays,
    string From,
    string To,
    string Currency,
    string TotalDailyBudget,
    string ModelVersion,
    JsonElement Allocations,
    JsonElement Baseline,
    JsonElement Projected,
    IReadOnlyList<string> Warnings,
    Guid CreatedBy,
    string CreatedByName,
    DateTime CreatedUtc,
    Guid? DecidedBy,
    string? DecidedByName,
    DateTime? DecidedUtc);

// --- Internal ai-service shapes (decimal strings, no tenant) ---

public sealed record CurveModelDto(
    string ModelType,
    string A,
    string B,
    string? R2,
    int UsableDays,
    int ExcludedDays,
    string ResidualSigma,
    string Confidence);

public sealed record FittedChannel(
    string Channel,
    CurveModelDto RevenueModel,
    CurveModelDto ConversionsModel,
    string Confidence,
    IReadOnlyList<string> Warnings);

public sealed record FitChannelInput(
    string Channel,
    IReadOnlyList<SimulationDailyRow> Rows);

public sealed record ProjectChannelInput(
    string Channel,
    CurveModelDto RevenueModel,
    CurveModelDto ConversionsModel,
    string Confidence,
    IReadOnlyList<string> Warnings,
    decimal CurrentDailySpend,
    decimal RecommendedMinDailySpend,
    decimal RecommendedMaxDailySpend,
    decimal HardMaxDailySpend,
    decimal HistoricalMaxDailySpend,
    decimal? Allocation);

public sealed record AiProjectResult(
    IReadOnlyList<ProjectChannelDto> Channels,
    string ModelBaselineDailySpend,
    string ModelBaselineDailyRevenue,
    string ModelBaselineDailyConversions,
    string? ModelBaselineBlendedRoas,
    string ProjectedDailyRevenue,
    string ProjectedDailyConversions,
    string? BlendedRoas,
    string ImpactLowDailyRevenue,
    string ImpactHighDailyRevenue,
    IReadOnlyList<string> Warnings);

/// <summary>ai-service unreachable/timeout/5xx/malformed: 503, never fabricated.</summary>
public sealed class SimulationUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Structured math error from ai-service (e.g. infeasible bounds).</summary>
public sealed class SimulationMathException(string code, string message)
    : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Validation failure with field errors + stable code/status.</summary>
public sealed class SimulationValidationException(
    IReadOnlyDictionary<string, string[]> errors,
    int status = 400,
    string code = "validation.failed",
    string? detail = null)
    : Exception(detail ?? "Validation failed.")
{
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Detail { get; } = detail;
}

/// <summary>One tenant-scoped daily channel aggregation row.</summary>
public sealed record SimulationDailyRow(
    DateOnly Date, decimal Spend, decimal Revenue, decimal Conversions);

public sealed record ChannelHistory(
    Channel Channel, IReadOnlyList<SimulationDailyRow> Rows);

public sealed record SimulationHistory(
    IReadOnlyList<ChannelHistory> Channels);

/// <summary>
/// Historical read door. Production implementation issues raw SQL only
/// through TenantScopedSql (injected @OrganizationId + RLS backstop);
/// tenant comes from ITenantContext, never a parameter.
/// </summary>
public interface ISimulationHistoryStore
{
    Task<SimulationHistory> GetHistoryAsync(DateRange range, CancellationToken ct);
}

/// <summary>
/// Curve-cache door (design §6): key contains org id + T7 generation
/// so sync invalidates simulator curves with analytics. Fail-open.
/// </summary>
public interface ISimulationCache
{
    Task<AnalyticsCacheEntry> GetAsync(
        Guid organizationId, int days, string canonical, CancellationToken ct);

    Task SetAsync(
        Guid organizationId, long generation, int days, string canonical,
        string value, CancellationToken ct);
}

public static class SimulationCacheKey
{
    public static string Build(
        Guid organizationId, long generation, int days, string canonical) =>
        $"v1:sim:{organizationId:D}:{generation}:{days}:" +
        Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
}

/// <summary>The Api-only ai-service math client (design §9).</summary>
public interface IAiSimulationClient
{
    Task<IReadOnlyList<FittedChannel>> FitAsync(
        IReadOnlyList<FitChannelInput> channels, CancellationToken ct);

    Task<AiProjectResult> ProjectAsync(
        string mode,
        decimal totalDailyBudget,
        IReadOnlyList<ProjectChannelInput> channels,
        CancellationToken ct);
}

public enum ScenarioDecisionOutcome
{
    Done,
    Idempotent,
    NotFound,
    OppositeDecision,
}

/// <summary>
/// Scenario persistence under the ambient tenant scope (EF filter +
/// RLS backstop). Mutations stage audit in the same transaction.
/// </summary>
public interface ISimulationScenarioStore
{
    Task SaveAsync(
        BudgetSimulationScenario scenario, AuditEntry audit, CancellationToken ct);

    Task<(IReadOnlyList<ScenarioListItemDto> Items, int Total)> ListAsync(
        BudgetSimulationScenarioStatus? status, int page, int pageSize,
        CancellationToken ct);

    /// <summary>Null for unknown AND cross-tenant ids (identical 404).</summary>
    Task<ScenarioDetailDto?> FindDetailAsync(Guid scenarioId, CancellationToken ct);

    Task<(ScenarioDecisionOutcome Outcome, ScenarioDetailDto? Detail)> DecideAsync(
        Guid scenarioId,
        BudgetSimulationScenarioStatus decision,
        Guid deciderUserId,
        DateTime nowUtc,
        AuditEntry audit,
        CancellationToken ct);
}
