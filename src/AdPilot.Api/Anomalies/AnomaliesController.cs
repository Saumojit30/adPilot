using System.Globalization;
using AdPilot.Api.Identity;
using AdPilot.Api.MembershipAccess;
using AdPilot.Application.Analytics;
using AdPilot.Application.Anomalies;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.Anomalies;

/// <summary>
/// Anomaly alerts endpoints (FR-5.2/5.3, US-6). List declares
/// anomalies.read (Viewer+); acknowledge/snooze/dismiss declare
/// anomalies.write (Analyst+ — first Analyst != Viewer split).
/// Permissions, never roles. Tenant only from the token; no-org
/// token is 403 tenant.forbidden; cross-tenant id is the identical
/// 404; dismissed ack/snooze is 409 anomaly.already_dismissed.
/// </summary>
[ApiController]
[Route("api/v1/anomalies")]
[Authorize]
public sealed class AnomaliesController(
    ListAnomalies list,
    AcknowledgeAnomaly acknowledge,
    SnoozeAnomaly snooze,
    DismissAnomaly dismiss,
    TimeProvider clock) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = Permissions.AnomaliesRead)]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] string? severity,
        [FromQuery] string? from,
        [FromQuery] string? to,
        [FromQuery] string? campaignId,
        [FromQuery] string? page,
        [FromQuery] string? pageSize,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();

        AnomalyStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<AnomalyStatus>(status, ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed))
            {
                statusFilter = parsed;
            }
            else
            {
                errors["status"] = [$"Unknown status '{status}'."];
            }
        }

        Severity? severityFilter = null;
        if (!string.IsNullOrWhiteSpace(severity))
        {
            if (Enum.TryParse<Severity>(severity, ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed))
            {
                severityFilter = parsed;
            }
            else
            {
                errors["severity"] = [$"Unknown severity '{severity}'."];
            }
        }

        DateOnly? fromDate = null;
        DateOnly? toDate = null;
        if ((from is null) != (to is null))
        {
            errors["from"] = ["Provide both from and to, or neither."];
        }
        else if (from is not null && to is not null)
        {
            if (!DateOnly.TryParseExact(
                    from, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsedFrom))
            {
                errors["from"] = ["from must be a yyyy-MM-dd date."];
            }
            else if (!DateOnly.TryParseExact(
                         to, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                         DateTimeStyles.None, out var parsedTo))
            {
                errors["to"] = ["to must be a yyyy-MM-dd date."];
            }
            else if (parsedFrom > parsedTo)
            {
                errors["from"] = ["from must not be after to."];
            }
            else if (parsedTo.DayNumber - parsedFrom.DayNumber + 1 > 366)
            {
                errors["to"] = ["Date range must not exceed 366 days."];
            }
            else
            {
                fromDate = parsedFrom;
                toDate = parsedTo;
            }
        }

        Guid? campaignFilter = null;
        if (!string.IsNullOrWhiteSpace(campaignId))
        {
            if (Guid.TryParse(campaignId, out var parsedCampaign))
            {
                campaignFilter = parsedCampaign;
            }
            else
            {
                errors["campaignId"] = ["campaignId must be a GUID."];
            }
        }

        var pagingOk = AnalyticsQueryParsing.TryParsePaging(
            page, pageSize, out var pageNumber, out var size, errors);
        if (!pagingOk || errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        var query = new AnomalyListQuery(
            statusFilter, severityFilter, fromDate, toDate,
            campaignFilter, pageNumber, size);
        return Ok(await list.ExecuteAsync(query, ct));
    }

    [HttpPost("{id:guid}/acknowledge")]
    [Authorize(Policy = Permissions.AnomaliesWrite)]
    public async Task<IActionResult> Acknowledge(Guid id, CancellationToken ct)
    {
        var result = await acknowledge.ExecuteAsync(
            id, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("{id:guid}/snooze")]
    [Authorize(Policy = Permissions.AnomaliesWrite)]
    public async Task<IActionResult> Snooze(
        Guid id, SnoozeAnomalyRequest request, CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var errors = new Dictionary<string, string[]>();
        if (request.SnoozeUntilUtc is not { } until)
        {
            errors["snoozeUntilUtc"] = ["snoozeUntilUtc is required."];
        }
        else if (until <= nowUtc)
        {
            errors["snoozeUntilUtc"] = ["snoozeUntilUtc must be in the future."];
        }
        else if (until > nowUtc.AddDays(90))
        {
            errors["snoozeUntilUtc"] =
                ["snoozeUntilUtc must be within 90 days."];
        }

        if (errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        var result = await snooze.ExecuteAsync(
            id, DateTime.SpecifyKind(request.SnoozeUntilUtc!.Value, DateTimeKind.Utc),
            AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("{id:guid}/dismiss")]
    [Authorize(Policy = Permissions.AnomaliesWrite)]
    public async Task<IActionResult> Dismiss(Guid id, CancellationToken ct)
    {
        var result = await dismiss.ExecuteAsync(
            id, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    private IActionResult ValidationProblem(
        Dictionary<string, string[]> errors) =>
        ProblemResults.Validation(
            HttpContext,
            new ValidationResult(errors.SelectMany(
                pair => pair.Value.Select(
                    message => new ValidationFailure(pair.Key, message)))));
}
