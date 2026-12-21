using System.Text.Json.Nodes;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Application.Mcp;

// T12 MCP contracts (FR-6.1/6.2, mcp-design.md, design §3–§6):
// report-token claims, the read-only tool catalogue with strict
// schemas, the result envelope outcome, and the recommendation read
// door. Tenant/user/role exist only in verified token claims — no
// tool schema declares them and unknown arguments are rejected.

/// <summary>MCP configuration (design §8). Key never committed/logged.</summary>
public sealed class McpOptions
{
    public const string SectionName = "Mcp";

    public string SigningKey { get; set; } = string.Empty;

    /// <summary>Per-organization call cap (FR-6.6, decision 6).</summary>
    public int RateLimitPerMinute { get; set; } = 60;

    /// <summary>True when a Development ephemeral key was generated.</summary>
    public bool IsEphemeral { get; set; }
}

/// <summary>Verified report-token claims (design §3).</summary>
public sealed record ReportTokenClaims(
    Guid UserId,
    Guid OrganizationId,
    Role Role,
    Guid ReportId);

/// <summary>
/// Report-token mint + validate (design §3, decision 2). Minting is
/// internal in T12 (tests/CI smoke; T14's POST /reports becomes the
/// production caller). Validation fails closed: any defect returns
/// null and no query may run.
/// </summary>
public interface IReportTokenService
{
    string Mint(
        Guid userId, Guid organizationId, Role role, Guid reportId);

    Task<ReportTokenClaims?> ValidateAsync(
        string token, CancellationToken ct);
}

/// <summary>One catalogue tool: name, permission, strict input schema.</summary>
public sealed record McpToolDefinition(
    string Name,
    string Description,
    string Permission,
    string InputSchemaJson,
    IReadOnlyList<string> AllowedArguments);

/// <summary>
/// The four read-only tools (FR-6.1, design §5). Schemas carry
/// additionalProperties:false and no tenant/user/role field; the
/// server re-validates arguments regardless of SDK leniency (SEC-1).
/// </summary>
public static class McpToolCatalog
{
    public const string PerformanceSummary = "get_performance_summary";
    public const string CampaignBreakdown = "get_campaign_breakdown";
    public const string ListAnomaliesTool = "list_anomalies";
    public const string BudgetRecommendations = "get_budget_recommendations";

    public static readonly IReadOnlyList<McpToolDefinition> All =
    [
        new(
            PerformanceSummary,
            "Performance totals and by-channel rows for a date range, " +
            "with change versus the previous period. Read-only.",
            Permissions.AnalyticsRead,
            """
            {"type":"object","additionalProperties":false,
             "required":["dateFrom","dateTo"],
             "properties":{
               "dateFrom":{"type":"string","format":"date"},
               "dateTo":{"type":"string","format":"date"},
               "compareToPrevious":{"type":"boolean","default":true}}}
            """,
            ["dateFrom", "dateTo", "compareToPrevious"]),
        new(
            CampaignBreakdown,
            "Top campaigns for a date range, sorted best-first by a " +
            "metric. Read-only.",
            Permissions.AnalyticsRead,
            """
            {"type":"object","additionalProperties":false,
             "required":["dateFrom","dateTo"],
             "properties":{
               "dateFrom":{"type":"string","format":"date"},
               "dateTo":{"type":"string","format":"date"},
               "channel":{"type":"string","enum":["google","meta","amazon"]},
               "sortBy":{"type":"string",
                 "enum":["spend","conversions","roas","cpa"],"default":"spend"},
               "limit":{"type":"integer","minimum":1,"maximum":50,"default":10}}}
            """,
            ["dateFrom", "dateTo", "channel", "sortBy", "limit"]),
        new(
            ListAnomaliesTool,
            "Anomalies detected in a date range with observed, expected, " +
            "severity and explanation. Read-only.",
            Permissions.AnomaliesRead,
            """
            {"type":"object","additionalProperties":false,
             "required":["dateFrom","dateTo"],
             "properties":{
               "dateFrom":{"type":"string","format":"date"},
               "dateTo":{"type":"string","format":"date"},
               "severity":{"type":"string","enum":["low","medium","high"]},
               "status":{"type":"string",
                 "enum":["open","acknowledged","snoozed","dismissed"],
                 "default":"open"},
               "limit":{"type":"integer","minimum":1,"maximum":50,"default":20}}}
            """,
            ["dateFrom", "dateTo", "severity", "status", "limit"]),
        new(
            BudgetRecommendations,
            "Budget reallocation recommendations with amounts, reasons " +
            "and expected impact range. Read-only.",
            Permissions.RecommendationsRead,
            """
            {"type":"object","additionalProperties":false,
             "properties":{
               "status":{"type":"string",
                 "enum":["pending","accepted","rejected"],"default":"pending"},
               "limit":{"type":"integer","minimum":1,"maximum":50,"default":20}}}
            """,
            ["status", "limit"]),
    ];

    public static McpToolDefinition? Find(string name) =>
        All.FirstOrDefault(t => t.Name == name);

    /// <summary>Tools the role may see (SEC-3 list filtering).</summary>
    public static IReadOnlyList<McpToolDefinition> ForRole(Role role) =>
        All.Where(t => Permissions.IsGranted(role, t.Permission)).ToList();
}

/// <summary>Stable structured error codes (design §6).</summary>
public static class McpErrorCodes
{
    public const string InvalidArguments = "mcp.invalid_arguments";
    public const string PermissionDenied = "mcp.permission_denied";
    public const string RateLimited = "mcp.rate_limited";
    public const string ToolError = "mcp.tool_error";
}

/// <summary>
/// One tool-call outcome: the mcp-design envelope on success, or a
/// structured error code + model-safe message. Never stack/SQL.
/// </summary>
public sealed record McpToolOutcome(
    JsonObject? Envelope,
    string? ErrorCode,
    string? ErrorMessage)
{
    public bool IsError => Envelope is null;

    public static McpToolOutcome Success(JsonObject envelope) =>
        new(envelope, null, null);

    public static McpToolOutcome Error(string code, string message) =>
        new(null, code, message);
}

/// <summary>One recommendation as the tool returns it; decimals strings.</summary>
public sealed record RecommendationDto(
    Guid Id,
    string FromChannel,
    string ToChannel,
    string Amount,
    string ExpectedImpactLow,
    string ExpectedImpactHigh,
    string Reason,
    string Status);

/// <summary>
/// Recommendation read door (design §5): tenant from ambient context,
/// empty until T16 writes rows. Currency is the org reporting
/// currency so amounts are never unitless (design §6).
/// </summary>
public interface IRecommendationStore
{
    Task<(string Currency, IReadOnlyList<RecommendationDto> Items, int Total)>
        ListAsync(
            RecommendationStatus status, int limit, CancellationToken ct);
}

/// <summary>
/// Tenant-data string sanitization (design §6, SEC-10 server half):
/// control characters stripped, capped at 200 chars. The value stays
/// data in a structured field, never instructions.
/// </summary>
public static class McpSanitizer
{
    public const int MaxLength = 200;

    public static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var cleaned = new string(
            value.Where(c => !char.IsControl(c)).ToArray());
        return cleaned.Length <= MaxLength
            ? cleaned
            : cleaned[..MaxLength];
    }
}
