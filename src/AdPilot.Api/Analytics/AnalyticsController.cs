using AdPilot.Api.Identity;
using AdPilot.Application.Analytics;
using AdPilot.Application.Tenancy;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.Analytics;

/// <summary>
/// Analytics endpoints (FR-4.1–FR-4.4, US-4/US-5). All declare
/// analytics.read (Viewer+, catalogue role V) — permissions, never
/// roles. Tenant comes only from the token; no-org token is 403
/// tenant.forbidden; another tenant's campaign id is the identical
/// 404. Parameter validation is whitelist-based: unknown metric /
/// groupBy / sort / channel / status values are 400, never silently
/// defaulted (design §1). CSV export FR-4.5 is deferred (proposal).
/// </summary>
[ApiController]
[Route("api/v1/analytics")]
[Authorize]
public sealed class AnalyticsController(
    AnalyticsService analytics, TimeProvider clock) : ControllerBase
{
    [HttpGet("overview")]
    [Authorize(Policy = Permissions.AnalyticsRead)]
    public async Task<IActionResult> Overview(
        [FromQuery] string? from, [FromQuery] string? to,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!AnalyticsQueryParsing.TryParseRange(from, to, clock, out var range, errors))
        {
            return ValidationProblem(errors);
        }

        return Ok(await analytics.GetOverviewAsync(range, ct));
    }

    [HttpGet("trend")]
    [Authorize(Policy = Permissions.AnalyticsRead)]
    public async Task<IActionResult> Trend(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? metric, [FromQuery] string? groupBy,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var rangeOk = AnalyticsQueryParsing.TryParseRange(
            from, to, clock, out var range, errors);
        var metricOk = AnalyticsMetricParsing.TryParse(
            string.IsNullOrWhiteSpace(metric) ? "spend" : metric,
            out var parsedMetric);
        if (!metricOk)
        {
            errors["metric"] = [$"Unknown metric '{metric}'."];
        }

        var group = string.IsNullOrWhiteSpace(groupBy)
            ? "none"
            : groupBy.Trim().ToLowerInvariant();
        if (group is not ("none" or "channel"))
        {
            errors["groupBy"] = ["groupBy must be none or channel."];
        }

        if (!rangeOk || !metricOk || errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        return Ok(await analytics.GetTrendAsync(
            range, parsedMetric, group == "channel", ct));
    }

    [HttpGet("channels")]
    [Authorize(Policy = Permissions.AnalyticsRead)]
    public async Task<IActionResult> Channels(
        [FromQuery] string? from, [FromQuery] string? to,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!AnalyticsQueryParsing.TryParseRange(from, to, clock, out var range, errors))
        {
            return ValidationProblem(errors);
        }

        return Ok(await analytics.GetChannelsAsync(range, ct));
    }

    [HttpGet("campaigns")]
    [Authorize(Policy = Permissions.AnalyticsRead)]
    public async Task<IActionResult> Campaigns(
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? channel, [FromQuery] string? status,
        [FromQuery] string? search, [FromQuery] string? sort,
        [FromQuery] string? page, [FromQuery] string? pageSize,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var ok = AnalyticsQueryParsing.TryParseRange(
            from, to, clock, out var range, errors);
        ok &= AnalyticsQueryParsing.TryParseChannelFilter(
            channel, out var channelFilter, errors);
        ok &= AnalyticsQueryParsing.TryParseStatusFilter(
            status, out var statusFilter, errors);
        ok &= AnalyticsQueryParsing.TryParseSort(
            sort, out var sortField, out var descending, errors);
        ok &= AnalyticsQueryParsing.TryParsePaging(
            page, pageSize, out var pageNumber, out var size, errors);
        if (search is { Length: > 200 })
        {
            errors["search"] = ["search must not exceed 200 characters."];
            ok = false;
        }

        if (!ok)
        {
            return ValidationProblem(errors);
        }

        var query = new CampaignQuery(
            range, channelFilter, statusFilter,
            string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            sortField, descending, pageNumber, size);
        return Ok(await analytics.GetCampaignsAsync(query, ct));
    }

    [HttpGet("campaigns/{id:guid}/daily")]
    [Authorize(Policy = Permissions.AnalyticsRead)]
    public async Task<IActionResult> CampaignDaily(
        Guid id, [FromQuery] string? from, [FromQuery] string? to,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!AnalyticsQueryParsing.TryParseRange(from, to, clock, out var range, errors))
        {
            return ValidationProblem(errors);
        }

        var result = await analytics.GetCampaignDailyAsync(id, range, ct);
        return result is null
            ? ProblemResults.NotFound(HttpContext, "Campaign not found.")
            : Ok(result);
    }

    private IActionResult ValidationProblem(
        Dictionary<string, string[]> errors) =>
        ProblemResults.Validation(
            HttpContext,
            new ValidationResult(errors.SelectMany(
                pair => pair.Value.Select(
                    message => new ValidationFailure(pair.Key, message)))));
}
