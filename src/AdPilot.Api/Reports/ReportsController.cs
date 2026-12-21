using System.Globalization;
using System.Text;
using AdPilot.Api.Identity;
using AdPilot.Api.MembershipAccess;
using AdPilot.Application.Analytics;
using AdPilot.Application.Reports;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.Reports;

/// <summary>
/// Reports endpoints (FR-6.3–6.5, US-7, design §2). POST queues
/// (reports.generate, Analyst+) and returns 202 — generation is the
/// Worker's async job (ADR-006), never synchronous in-request.
/// List/detail/export declare reports.read (Viewer+); the tool-call
/// log declares reports.generate (Analyst+). Permissions, never
/// roles. Tenant/actor only from the token; no-org token is 403
/// tenant.forbidden; cross-tenant id is the identical 404. The
/// report token never appears in any response.
/// </summary>
[ApiController]
[Route("api/v1/reports")]
[Authorize]
public sealed class ReportsController(
    QueueReport queue,
    ListReports list,
    GetReport get,
    ListReportToolCalls toolCalls,
    ExportReport export) : ControllerBase
{
    [HttpPost]
    [Authorize(Policy = Permissions.ReportsGenerate)]
    public async Task<IActionResult> Queue(
        QueueReportRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var prompt = request.Prompt?.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            errors["prompt"] = ["prompt is required."];
        }
        else if (prompt.Length > 2000)
        {
            errors["prompt"] = ["prompt must not exceed 2000 characters."];
        }

        DateOnly from = default;
        DateOnly to = default;
        if (!TryParseDate(request.From, out from))
        {
            errors["from"] = ["from must be a yyyy-MM-dd date."];
        }

        if (!TryParseDate(request.To, out to))
        {
            errors["to"] = ["to must be a yyyy-MM-dd date."];
        }

        if (errors.Count == 0)
        {
            if (from > to)
            {
                errors["from"] = ["from must not be after to."];
            }
            else if (to.DayNumber - from.DayNumber + 1 > 366)
            {
                errors["to"] = ["Date range must not exceed 366 days."];
            }
        }

        if (errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        var queued = await queue.ExecuteAsync(
            prompt!, from, to, AuditContextFactory.From(HttpContext), ct);
        return StatusCode(StatusCodes.Status202Accepted, queued);
    }

    [HttpGet]
    [Authorize(Policy = Permissions.ReportsRead)]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] string? page,
        [FromQuery] string? pageSize,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        ReportStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<ReportStatus>(status, ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed))
            {
                statusFilter = parsed;
            }
            else
            {
                errors["status"] = [$"Unknown status '{status}'."];
            }
        }

        var pagingOk = AnalyticsQueryParsing.TryParsePaging(
            page, pageSize, out var pageNumber, out var size, errors);
        if (!pagingOk || errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        return Ok(await list.ExecuteAsync(statusFilter, pageNumber, size, ct));
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = Permissions.ReportsRead)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var result = await get.ExecuteAsync(id, ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpGet("{id:guid}/tool-calls")]
    [Authorize(Policy = Permissions.ReportsGenerate)]
    public async Task<IActionResult> ToolCalls(Guid id, CancellationToken ct)
    {
        var result = await toolCalls.ExecuteAsync(id, ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpGet("{id:guid}/export")]
    [Authorize(Policy = Permissions.ReportsRead)]
    public async Task<IActionResult> Export(
        Guid id, [FromQuery] string? format, CancellationToken ct)
    {
        // Markdown only in v1; PDF deferred per PRD cut order
        // (decision 6) — format=pdf is a validation error, not a
        // silent markdown substitution.
        if (!string.IsNullOrWhiteSpace(format)
            && !string.Equals(format, "md", StringComparison.OrdinalIgnoreCase))
        {
            return ValidationProblem(new Dictionary<string, string[]>
            {
                ["format"] = ["format must be 'md' (PDF export is deferred)."],
            });
        }

        var result = await export.ExecuteAsync(id, ct);
        if (!result.IsSuccess)
        {
            return ProblemResults.FromResult(HttpContext, result);
        }

        var report = result.Value!;
        var markdown = new StringBuilder(report.ContentMarkdown ?? string.Empty);
        if (report.Citations.Count > 0)
        {
            markdown.AppendLine();
            markdown.AppendLine();
            markdown.AppendLine("## Citations");
            foreach (var citation in report.Citations)
            {
                markdown.AppendLine(
                    $"- [tc:{citation.ToolCallId}] {citation.ToolName}");
            }
        }

        return File(
            Encoding.UTF8.GetBytes(markdown.ToString()),
            "text/markdown",
            $"report-{id:N}.md");
    }

    private static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(
            value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);

    private IActionResult ValidationProblem(
        Dictionary<string, string[]> errors) =>
        ProblemResults.Validation(
            HttpContext,
            new ValidationResult(errors.SelectMany(
                pair => pair.Value.Select(
                    message => new ValidationFailure(pair.Key, message)))));
}
