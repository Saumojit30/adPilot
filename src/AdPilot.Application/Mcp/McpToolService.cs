using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AdPilot.Application.Analytics;
using AdPilot.Application.Anomalies;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.Logging;

namespace AdPilot.Application.Mcp;

// T12 tool dispatcher (FR-6.1/6.2/6.6, design §4–§7): the single
// door every authenticated MCP call passes through, regardless of
// SDK binding behaviour. Permission re-checked per call (SEC-4),
// arguments validated server-side with unknown properties rejected
// (SEC-1), tenant scope from token claims only (SEC-2), bounded
// decimal-string envelope, one fail-closed audit row per call.
// The Mcp host is a thin transport adapter over this service.

public sealed class McpToolService(
    AnalyticsService analytics,
    ListAnomalies listAnomalies,
    IRecommendationStore recommendations,
    IAnalyticsStore analyticsStore,
    IAuditWriter auditWriter,
    ITenantScope tenantScope,
    McpRateLimiter rateLimiter,
    McpToolCallSequencer sequencer,
    TimeProvider clock,
    ILogger<McpToolService> logger)
{
    private const int MaxRangeDays = 366;
    private const int MaxLimit = 50;

    /// <summary>Tools visible to the role (SEC-3).</summary>
    public IReadOnlyList<McpToolDefinition> ListTools(Role role) =>
        McpToolCatalog.ForRole(role);

    public async Task<McpToolOutcome> CallAsync(
        ReportTokenClaims claims,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        string? correlationId,
        CancellationToken ct)
    {
        var toolCallId = sequencer.Next(claims.ReportId);
        var stopwatch = Stopwatch.StartNew();
        var args = arguments ?? new Dictionary<string, JsonElement>();
        var definition = McpToolCatalog.Find(toolName);

        // Ambient tenant scope from verified claims only; disposed in
        // finally so AsyncLocal never leaks into the next request.
        using var scope = tenantScope.BeginOrganization(
            claims.OrganizationId, claims.UserId, claims.Role);

        McpToolOutcome outcome;
        var auditAction = AuditActions.ReportToolCalled;
        var outcomeName = "succeeded";
        var rowCount = 0;
        IReadOnlyDictionary<string, object?> auditArgs =
            ArgumentNamesOnly(args);

        try
        {
            if (definition is null)
            {
                auditAction = AuditActions.ReportToolDenied;
                outcomeName = "denied_unknown_tool";
                outcome = McpToolOutcome.Error(
                    McpErrorCodes.InvalidArguments,
                    $"Unknown tool '{McpSanitizer.Sanitize(toolName)}'.");
            }
            else if (!Permissions.IsGranted(claims.Role, definition.Permission))
            {
                // SEC-4: re-checked on every call, list visibility aside.
                auditAction = AuditActions.ReportToolDenied;
                outcomeName = "denied_permission";
                outcome = McpToolOutcome.Error(
                    McpErrorCodes.PermissionDenied,
                    $"Tool '{definition.Name}' requires " +
                    $"{definition.Permission}.");
            }
            else if (!TryValidate(
                         definition, args, out var validated, out var error))
            {
                outcomeName = "invalid_arguments";
                outcome = McpToolOutcome.Error(
                    McpErrorCodes.InvalidArguments, error);
            }
            else if (!rateLimiter.TryAcquire(
                         claims.OrganizationId, claims.ReportId))
            {
                auditAction = AuditActions.ReportToolDenied;
                outcomeName = "denied_rate_limited";
                auditArgs = validated.AuditArguments;
                outcome = McpToolOutcome.Error(
                    McpErrorCodes.RateLimited,
                    "Rate limit exceeded for this organization or report.");
            }
            else
            {
                auditArgs = validated.AuditArguments;
                var result = await ExecuteAsync(
                    definition, validated, toolCallId, ct);
                rowCount = result.RowCount;
                outcome = McpToolOutcome.Success(result.Envelope);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Structured, model-safe error: no stack, SQL, or existence
            // hints (design §6). Detail goes to structured logs only.
            logger.LogError(
                ex,
                "MCP tool {Tool} failed for report {ReportId}.",
                toolName, claims.ReportId);
            outcomeName = "tool_error";
            outcome = McpToolOutcome.Error(
                McpErrorCodes.ToolError,
                "The tool failed to retrieve data.");
        }

        stopwatch.Stop();

        // Fail-closed audit (decision 6): no unaudited data egress.
        // If the audit write fails, the call fails and any envelope
        // is withheld.
        try
        {
            await auditWriter.WriteAsync(
                AuditEntry.Create(
                    claims.OrganizationId,
                    claims.UserId,
                    auditAction,
                    McpSanitizer.Sanitize(toolName),
                    new RequestAuditContext(correlationId, null),
                    ("reportId", claims.ReportId.ToString()),
                    ("toolCallId", toolCallId.ToString(
                        CultureInfo.InvariantCulture)),
                    ("arguments", auditArgs),
                    ("rowCount", rowCount),
                    ("latencyMs", stopwatch.ElapsedMilliseconds),
                    ("outcome", outcomeName)),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex,
                "MCP audit write failed for tool {Tool} report {ReportId}; " +
                "failing the call.",
                toolName, claims.ReportId);
            return McpToolOutcome.Error(
                McpErrorCodes.ToolError,
                "The tool failed to retrieve data.");
        }

        return outcome;
    }

    private async Task<(JsonObject Envelope, int RowCount)> ExecuteAsync(
        McpToolDefinition definition,
        ValidatedArguments args,
        long toolCallId,
        CancellationToken ct) =>
        definition.Name switch
        {
            McpToolCatalog.PerformanceSummary =>
                await PerformanceSummaryAsync(args, toolCallId, ct),
            McpToolCatalog.CampaignBreakdown =>
                await CampaignBreakdownAsync(args, toolCallId, ct),
            McpToolCatalog.ListAnomaliesTool =>
                await AnomaliesAsync(args, toolCallId, ct),
            McpToolCatalog.BudgetRecommendations =>
                await RecommendationsAsync(args, toolCallId, ct),
            _ => throw new InvalidOperationException(
                $"No executor for tool {definition.Name}."),
        };

    private async Task<(JsonObject, int)> PerformanceSummaryAsync(
        ValidatedArguments args, long toolCallId, CancellationToken ct)
    {
        var overview = await analytics.GetOverviewAsync(args.Range!, ct);
        var totals = new JsonObject
        {
            ["spend"] = Change(overview.Totals.Spend, args.CompareToPrevious),
            ["impressions"] = Change(
                overview.Totals.Impressions, args.CompareToPrevious),
            ["clicks"] = Change(overview.Totals.Clicks, args.CompareToPrevious),
            ["conversions"] = Change(
                overview.Totals.Conversions, args.CompareToPrevious),
            ["revenue"] = Change(
                overview.Totals.Revenue, args.CompareToPrevious),
            ["ctrPct"] = Change(overview.Totals.CtrPct, args.CompareToPrevious),
            ["cpc"] = Change(overview.Totals.Cpc, args.CompareToPrevious),
            ["cpm"] = Change(overview.Totals.Cpm, args.CompareToPrevious),
            ["cvrPct"] = Change(overview.Totals.CvrPct, args.CompareToPrevious),
            ["cpa"] = Change(overview.Totals.Cpa, args.CompareToPrevious),
            ["roas"] = Change(overview.Totals.Roas, args.CompareToPrevious),
        };
        var byChannel = new JsonArray(
            overview.ByChannel.Select(ChannelNode).ToArray<JsonNode?>());
        var data = new JsonObject
        {
            ["totals"] = totals,
            ["byChannel"] = byChannel,
            ["lastSyncUtc"] = overview.LastSyncUtc,
            ["isStale"] = overview.IsStale,
        };
        if (args.CompareToPrevious)
        {
            data["previousRange"] = RangeNode(overview.PreviousRange);
        }

        var envelope = Envelope(
            toolCallId, overview.Currency, overview.Range,
            overview.ByChannel.Count, truncated: false, data);
        return (envelope, overview.ByChannel.Count);
    }

    private async Task<(JsonObject, int)> CampaignBreakdownAsync(
        ValidatedArguments args, long toolCallId, CancellationToken ct)
    {
        var query = new CampaignQuery(
            args.Range!,
            args.Channel,
            Status: null,
            Search: null,
            args.SortField,
            // Best-first (design §5): cpa ascending, the rest descending.
            Descending: args.SortField != CampaignSortField.Cpa,
            Page: 1,
            PageSize: args.Limit);
        var page = await analytics.GetCampaignsAsync(query, ct);
        var campaigns = new JsonArray(page.Items.Select(item =>
            (JsonNode)new JsonObject
            {
                ["id"] = item.Id.ToString(),
                ["name"] = McpSanitizer.Sanitize(item.Name),
                ["channel"] = item.Channel,
                ["status"] = item.Status,
                ["adAccountId"] = item.AdAccountId.ToString(),
                ["adAccountName"] = McpSanitizer.Sanitize(item.AdAccountName),
                ["spend"] = item.Spend,
                ["impressions"] = item.Impressions,
                ["clicks"] = item.Clicks,
                ["conversions"] = item.Conversions,
                ["revenue"] = item.Revenue,
                ["ctrPct"] = item.CtrPct,
                ["cpc"] = item.Cpc,
                ["cpm"] = item.Cpm,
                ["cvrPct"] = item.CvrPct,
                ["cpa"] = item.Cpa,
                ["roas"] = item.Roas,
            }).ToArray());
        var data = new JsonObject { ["campaigns"] = campaigns };
        var envelope = Envelope(
            toolCallId, page.Currency, page.Range,
            page.Items.Count, page.Total > page.Items.Count, data);
        return (envelope, page.Items.Count);
    }

    private async Task<(JsonObject, int)> AnomaliesAsync(
        ValidatedArguments args, long toolCallId, CancellationToken ct)
    {
        var page = await listAnomalies.ExecuteAsync(
            new AnomalyListQuery(
                args.AnomalyStatus,
                args.Severity,
                args.Range!.From,
                args.Range.To,
                CampaignId: null,
                Page: 1,
                PageSize: args.Limit),
            ct);
        var info = await analyticsStore.GetOrgInfoAsync(ct);
        var anomalies = new JsonArray(page.Items.Select(item =>
            (JsonNode)new JsonObject
            {
                ["id"] = item.Id.ToString(),
                ["campaignId"] = item.CampaignId.ToString(),
                ["campaignName"] = McpSanitizer.Sanitize(item.CampaignName),
                ["channel"] = item.Channel.ToLowerInvariant(),
                ["metric"] = item.Metric.ToLowerInvariant(),
                ["metricDate"] = item.MetricDate.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["observed"] = item.Observed,
                ["expected"] = item.Expected,
                ["score"] = item.Score,
                ["severity"] = item.Severity.ToLowerInvariant(),
                ["status"] = item.Status.ToLowerInvariant(),
                ["explanation"] = McpSanitizer.Sanitize(item.Explanation),
                ["snoozedUntilUtc"] = item.SnoozedUntilUtc is { } until
                    ? FormatUtc(until)
                    : null,
            }).ToArray());
        var data = new JsonObject { ["anomalies"] = anomalies };
        var envelope = Envelope(
            toolCallId, info.Currency, DateRangeDto.Of(args.Range),
            page.Items.Count, page.Total > page.Items.Count, data);
        return (envelope, page.Items.Count);
    }

    private async Task<(JsonObject, int)> RecommendationsAsync(
        ValidatedArguments args, long toolCallId, CancellationToken ct)
    {
        var (currency, items, total) = await recommendations.ListAsync(
            args.RecommendationStatus, args.Limit, ct);
        var rows = new JsonArray(items.Select(item =>
            (JsonNode)new JsonObject
            {
                ["id"] = item.Id.ToString(),
                ["fromChannel"] = item.FromChannel,
                ["toChannel"] = item.ToChannel,
                ["amount"] = item.Amount,
                ["expectedImpactLow"] = item.ExpectedImpactLow,
                ["expectedImpactHigh"] = item.ExpectedImpactHigh,
                ["reason"] = McpSanitizer.Sanitize(item.Reason),
                ["status"] = item.Status,
            }).ToArray());
        var data = new JsonObject { ["recommendations"] = rows };
        var envelope = Envelope(
            toolCallId, currency, range: null,
            items.Count, total > items.Count, data);
        return (envelope, items.Count);
    }

    private JsonObject Envelope(
        long toolCallId,
        string currency,
        DateRangeDto? range,
        int rowCount,
        bool truncated,
        JsonObject data) =>
        new()
        {
            // String sequence per mcp-design envelope example; T13
            // citations [tc:n] depend on it (design §6).
            ["toolCallId"] = toolCallId.ToString(CultureInfo.InvariantCulture),
            ["asOfUtc"] = FormatUtc(clock.GetUtcNow().UtcDateTime),
            ["currency"] = currency,
            ["range"] = range is null ? null : RangeNode(range),
            ["rowCount"] = rowCount,
            ["truncated"] = truncated,
            ["data"] = data,
        };

    private static JsonObject RangeNode(DateRangeDto range) =>
        new() { ["from"] = range.From, ["to"] = range.To };

    private static JsonObject ChannelNode(ChannelTotalsDto channel) =>
        new()
        {
            ["channel"] = channel.Channel,
            ["spend"] = channel.Spend,
            ["impressions"] = channel.Impressions,
            ["clicks"] = channel.Clicks,
            ["conversions"] = channel.Conversions,
            ["revenue"] = channel.Revenue,
            ["ctrPct"] = channel.CtrPct,
            ["cpc"] = channel.Cpc,
            ["cpm"] = channel.Cpm,
            ["cvrPct"] = channel.CvrPct,
            ["cpa"] = channel.Cpa,
            ["roas"] = channel.Roas,
        };

    private static JsonObject Change(MetricChangeDto change, bool compare)
    {
        var node = new JsonObject { ["value"] = ValueNode(change.Value) };
        if (compare)
        {
            node["previous"] = ValueNode(change.Previous);
            // Decimal string like every other ratio (design §6);
            // undefined stays null, never 0.
            node["changePct"] = change.ChangePct is { } pct
                ? MetricCalculator.FormatTrimmed(pct)
                : null;
        }

        return node;
    }

    private static JsonNode? ValueNode(object? value) => value switch
    {
        null => null,
        string text => JsonValue.Create(text),
        long number => JsonValue.Create(number),
        int number => JsonValue.Create(number),
        _ => JsonValue.Create(value.ToString()),
    };

    private static string FormatUtc(DateTime utc) =>
        utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static IReadOnlyDictionary<string, object?> ArgumentNamesOnly(
        IReadOnlyDictionary<string, JsonElement> args) =>
        new Dictionary<string, object?>
        {
            // Invalid/denied calls: names only, so injected strings
            // never land in the audit log (design §7 sanitized args).
            ["argumentNames"] = args.Keys
                .Select(McpSanitizer.Sanitize)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray(),
        };

    // ---- Argument validation (design §5, SEC-1/7/8) ----

    private sealed record ValidatedArguments(
        DateRange? Range,
        bool CompareToPrevious,
        Channel? Channel,
        CampaignSortField SortField,
        Severity? Severity,
        AnomalyStatus? AnomalyStatus,
        RecommendationStatus RecommendationStatus,
        int Limit,
        IReadOnlyDictionary<string, object?> AuditArguments);

    private static bool TryValidate(
        McpToolDefinition definition,
        IReadOnlyDictionary<string, JsonElement> args,
        out ValidatedArguments validated,
        out string error)
    {
        validated = null!;
        error = string.Empty;

        // SEC-1: unknown properties rejected, never ignored — an
        // organizationId argument queries nothing.
        foreach (var key in args.Keys)
        {
            if (!definition.AllowedArguments.Contains(key))
            {
                error = $"Unknown argument '{McpSanitizer.Sanitize(key)}' " +
                        $"for tool '{definition.Name}'.";
                return false;
            }
        }

        var audit = new Dictionary<string, object?>();
        DateRange? range = null;
        var needsRange = definition.Name != McpToolCatalog.BudgetRecommendations;
        if (needsRange)
        {
            if (!TryDate(args, "dateFrom", out var from, out error)
                || !TryDate(args, "dateTo", out var to, out error))
            {
                return false;
            }

            if (from > to)
            {
                error = "dateFrom must be on or before dateTo.";
                return false;
            }

            range = new DateRange(from, to);
            if (range.Days > MaxRangeDays)
            {
                // SEC-7.
                error = $"Date range exceeds {MaxRangeDays} days.";
                return false;
            }

            audit["dateFrom"] = from.ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture);
            audit["dateTo"] = to.ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        var compare = true;
        if (args.TryGetValue("compareToPrevious", out var compareElement))
        {
            if (compareElement.ValueKind is not (JsonValueKind.True
                or JsonValueKind.False))
            {
                error = "compareToPrevious must be a boolean.";
                return false;
            }

            compare = compareElement.GetBoolean();
            audit["compareToPrevious"] = compare;
        }

        Channel? channel = null;
        if (args.TryGetValue("channel", out var channelElement))
        {
            if (!TryEnum(channelElement, out Channel parsedChannel))
            {
                error = "channel must be one of google, meta, amazon.";
                return false;
            }

            channel = parsedChannel;
            audit["channel"] = channelElement.GetString();
        }

        var sortField = CampaignSortField.Spend;
        if (args.TryGetValue("sortBy", out var sortElement))
        {
            var sort = sortElement.ValueKind == JsonValueKind.String
                ? sortElement.GetString()
                : null;
            sortField = sort switch
            {
                "spend" => CampaignSortField.Spend,
                "conversions" => CampaignSortField.Conversions,
                "roas" => CampaignSortField.Roas,
                "cpa" => CampaignSortField.Cpa,
                _ => CampaignSortField.Name,
            };
            if (sortField == CampaignSortField.Name)
            {
                error = "sortBy must be one of spend, conversions, roas, cpa.";
                return false;
            }

            audit["sortBy"] = sort;
        }

        Severity? severity = null;
        if (args.TryGetValue("severity", out var severityElement))
        {
            if (!TryEnum(severityElement, out Severity parsedSeverity))
            {
                error = "severity must be one of low, medium, high.";
                return false;
            }

            severity = parsedSeverity;
            audit["severity"] = severityElement.GetString();
        }

        AnomalyStatus? anomalyStatus = Domain.AnomalyStatus.Open;
        if (definition.Name == McpToolCatalog.ListAnomaliesTool
            && args.TryGetValue("status", out var statusElement))
        {
            if (!TryEnum(statusElement, out AnomalyStatus parsedStatus))
            {
                error = "status must be one of open, acknowledged, " +
                        "snoozed, dismissed.";
                return false;
            }

            anomalyStatus = parsedStatus;
            audit["status"] = statusElement.GetString();
        }

        var recommendationStatus = Domain.RecommendationStatus.Pending;
        if (definition.Name == McpToolCatalog.BudgetRecommendations
            && args.TryGetValue("status", out var recStatusElement))
        {
            if (!TryEnum(
                    recStatusElement, out RecommendationStatus parsedRec))
            {
                error = "status must be one of pending, accepted, rejected.";
                return false;
            }

            recommendationStatus = parsedRec;
            audit["status"] = recStatusElement.GetString();
        }

        var limit = definition.Name == McpToolCatalog.CampaignBreakdown
            ? 10
            : 20;
        if (args.TryGetValue("limit", out var limitElement))
        {
            // SEC-8: above 50 rejected, never silently capped; floats
            // and strings are not integers.
            if (limitElement.ValueKind != JsonValueKind.Number
                || !limitElement.TryGetInt32(out limit)
                || limit < 1
                || limit > MaxLimit)
            {
                error = $"limit must be an integer between 1 and {MaxLimit}.";
                return false;
            }

            audit["limit"] = limit;
        }

        validated = new ValidatedArguments(
            range, compare, channel, sortField, severity,
            anomalyStatus, recommendationStatus, limit, audit);
        return true;
    }

    private static bool TryDate(
        IReadOnlyDictionary<string, JsonElement> args,
        string name,
        out DateOnly date,
        out string error)
    {
        date = default;
        error = string.Empty;
        if (!args.TryGetValue(name, out var element)
            || element.ValueKind != JsonValueKind.String
            || !DateOnly.TryParseExact(
                element.GetString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            error = $"{name} is required as a yyyy-MM-dd date.";
            return false;
        }

        return true;
    }

    /// <summary>Lowercase enum wire values only; numeric strings rejected.</summary>
    private static bool TryEnum<TEnum>(JsonElement element, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (string.Equals(
                    name.ToLowerInvariant(), text, StringComparison.Ordinal))
            {
                value = Enum.Parse<TEnum>(name);
                return true;
            }
        }

        return false;
    }
}
