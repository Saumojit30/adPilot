using System.Globalization;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Api.Identity;
using AdPilot.Api.MembershipAccess;
using AdPilot.Application.Identity;
using AdPilot.Application.Simulations;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.Simulations;

/// <summary>
/// Budget simulator endpoints (FR-7.2/7.3, US-8, T16 design §5).
/// Baseline/project declare simulations.read (Viewer+ — a pure
/// what-if over numbers a Viewer already sees); save/accept/reject
/// declare simulations.save (Analyst+). Permissions, never roles.
/// Tenant/actor only from the token; no-org token is 403
/// tenant.forbidden; cross-tenant scenario id is the identical 404.
/// Money inputs must be decimal strings — a JSON number is a 400,
/// unknown fields are rejected, nothing is clamped server-side.
/// Baseline/project write no audit rows.
/// </summary>
[ApiController]
[Route("api/v1/simulations")]
[Authorize]
public sealed class SimulationsController(SimulationService simulations)
    : ControllerBase
{
    [HttpGet("baseline")]
    [Authorize(Policy = Permissions.SimulationsRead)]
    public async Task<IActionResult> Baseline(
        [FromQuery] string? days, CancellationToken ct)
    {
        if (!TryParseDays(days, out var windowDays, out var error))
        {
            return ValidationProblem(new Dictionary<string, string[]>
            {
                ["days"] = [error],
            });
        }

        try
        {
            return Ok(await simulations.GetBaselineAsync(windowDays, ct));
        }
        catch (SimulationUnavailableException)
        {
            return Unavailable();
        }
    }

    [HttpPost("project")]
    [Authorize(Policy = Permissions.SimulationsRead)]
    public async Task<IActionResult> Project(
        JsonElement body, CancellationToken ct)
    {
        if (!TryParseProject(body, allowName: false, out var input, out var errors))
        {
            return ValidationProblem(errors);
        }

        try
        {
            return Ok(await simulations.ProjectAsync(input!, ct));
        }
        catch (SimulationValidationException ex)
        {
            return SimulationProblem(ex);
        }
        catch (SimulationUnavailableException)
        {
            return Unavailable();
        }
    }

    [HttpPost("scenarios")]
    [Authorize(Policy = Permissions.SimulationsSave)]
    public async Task<IActionResult> SaveScenario(
        JsonElement body, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        string? name = null;
        if (body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("name", out var nameElement))
        {
            if (nameElement.ValueKind == JsonValueKind.String)
            {
                name = nameElement.GetString()?.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            errors["name"] = ["name is required."];
        }
        else if (name.Length > 120)
        {
            errors["name"] = ["name must not exceed 120 characters."];
        }

        if (!TryParseProject(body, allowName: true, out var input, out var projectErrors))
        {
            foreach (var pair in projectErrors)
            {
                errors[pair.Key] = pair.Value;
            }
        }

        if (errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        try
        {
            var saved = await simulations.SaveScenarioAsync(
                new SaveScenarioInput(name!, input!),
                AuditContextFactory.From(HttpContext), ct);
            return StatusCode(StatusCodes.Status201Created, saved);
        }
        catch (SimulationValidationException ex)
        {
            return SimulationProblem(ex);
        }
        catch (SimulationUnavailableException)
        {
            return Unavailable();
        }
    }

    [HttpGet("scenarios")]
    [Authorize(Policy = Permissions.SimulationsRead)]
    public async Task<IActionResult> ListScenarios(
        [FromQuery] string? status,
        [FromQuery] string? page,
        [FromQuery] string? pageSize,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        BudgetSimulationScenarioStatus? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (Enum.TryParse<BudgetSimulationScenarioStatus>(
                    status, ignoreCase: true, out var parsed)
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

        return Ok(await simulations.ListScenariosAsync(
            statusFilter, pageNumber, size, ct));
    }

    [HttpGet("scenarios/{id:guid}")]
    [Authorize(Policy = Permissions.SimulationsRead)]
    public async Task<IActionResult> GetScenario(Guid id, CancellationToken ct)
    {
        var result = await simulations.GetScenarioAsync(id, ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("scenarios/{id:guid}/accept")]
    [Authorize(Policy = Permissions.SimulationsSave)]
    public Task<IActionResult> AcceptScenario(Guid id, CancellationToken ct) =>
        Decide(id, BudgetSimulationScenarioStatus.Accepted, ct);

    [HttpPost("scenarios/{id:guid}/reject")]
    [Authorize(Policy = Permissions.SimulationsSave)]
    public Task<IActionResult> RejectScenario(Guid id, CancellationToken ct) =>
        Decide(id, BudgetSimulationScenarioStatus.Rejected, ct);

    private async Task<IActionResult> Decide(
        Guid id, BudgetSimulationScenarioStatus decision, CancellationToken ct)
    {
        var result = await simulations.DecideScenarioAsync(
            id, decision, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    private IActionResult Unavailable() =>
        ProblemResults.FromResult(
            HttpContext,
            IdentityResult<object>.Failure(
                503, "simulation.unavailable",
                "The simulator math service is unavailable. " +
                "Try again shortly."));

    private IActionResult SimulationProblem(SimulationValidationException ex)
    {
        if (ex.Code == "validation.failed")
        {
            return ValidationProblem(
                ex.Errors.ToDictionary(p => p.Key, p => p.Value));
        }

        var problem = new Dictionary<string, object?>
        {
            ["type"] =
                $"https://adpilot.dev/problems/{ex.Code.Replace('.', '-')}",
            ["title"] = "Simulator request failed",
            ["status"] = ex.Status,
            ["code"] = ex.Code,
            ["detail"] = ex.Detail,
            ["errors"] = ex.Errors,
            ["correlationId"] = HttpContext.Items.TryGetValue(
                Diagnostics.CorrelationId.HeaderName, out var value)
                ? value as string
                : null,
        };
        return new ContentResult
        {
            Content = JsonSerializer.Serialize(problem),
            ContentType = "application/problem+json",
            StatusCode = ex.Status,
        };
    }

    private static bool TryParseDays(
        string? days, out int windowDays, out string error)
    {
        windowDays = 30;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(days))
        {
            return true;
        }

        if (int.TryParse(days, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed)
            && SimulationModel.AllowedWindowDays.Contains(parsed))
        {
            windowDays = parsed;
            return true;
        }

        error = "days must be one of 30, 60, 90.";
        return false;
    }

    /// <summary>
    /// Strict shape parsing: unknown fields rejected (a body naming
    /// another organization is an unknown field — the token's tenant
    /// wins regardless), money must be decimal strings with at most
    /// 2dp, allocations exactly {channel, dailySpend} objects.
    /// </summary>
    private static bool TryParseProject(
        JsonElement body,
        bool allowName,
        out ProjectInput? input,
        out Dictionary<string, string[]> errors)
    {
        input = null;
        errors = new Dictionary<string, string[]>();
        if (body.ValueKind != JsonValueKind.Object)
        {
            errors["body"] = ["Request body must be a JSON object."];
            return false;
        }

        var allowed = new HashSet<string>
        {
            "windowDays", "totalDailyBudget", "mode", "allocations",
        };
        if (allowName)
        {
            allowed.Add("name");
        }

        foreach (var property in body.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                errors[property.Name] = [$"Unknown field '{property.Name}'."];
            }
        }

        var windowDays = 30;
        if (body.TryGetProperty("windowDays", out var daysElement))
        {
            if (daysElement.ValueKind == JsonValueKind.Number
                && daysElement.TryGetInt32(out var parsedDays)
                && SimulationModel.AllowedWindowDays.Contains(parsedDays))
            {
                windowDays = parsedDays;
            }
            else
            {
                errors["windowDays"] = ["windowDays must be one of 30, 60, 90."];
            }
        }

        decimal total = 0;
        if (!body.TryGetProperty("totalDailyBudget", out var totalElement))
        {
            errors["totalDailyBudget"] = ["totalDailyBudget is required."];
        }
        else if (!TryParseMoney(totalElement, out total))
        {
            errors["totalDailyBudget"] =
            [
                "totalDailyBudget must be a decimal string with at most " +
                "2 decimal places.",
            ];
        }

        string? mode = null;
        if (body.TryGetProperty("mode", out var modeElement)
            && modeElement.ValueKind == JsonValueKind.String)
        {
            mode = modeElement.GetString();
        }

        if (mode is not ("custom" or "optimize"))
        {
            errors["mode"] = ["mode must be 'custom' or 'optimize'."];
        }

        Dictionary<string, decimal>? allocations = null;
        var hasAllocations = body.TryGetProperty(
            "allocations", out var allocationsElement)
            && allocationsElement.ValueKind != JsonValueKind.Null;
        if (mode == "optimize" && hasAllocations)
        {
            errors["allocations"] =
                ["allocations must be absent in optimize mode."];
        }
        else if (mode == "custom")
        {
            if (!hasAllocations
                || allocationsElement.ValueKind != JsonValueKind.Array)
            {
                errors["allocations"] =
                    ["allocations are required in custom mode."];
            }
            else
            {
                allocations = new Dictionary<string, decimal>();
                foreach (var item in allocationsElement.EnumerateArray())
                {
                    ParseAllocation(item, allocations, errors);
                }
            }
        }

        if (errors.Count > 0)
        {
            return false;
        }

        input = new ProjectInput(windowDays, total, mode!, allocations);
        return true;
    }

    private static void ParseAllocation(
        JsonElement item,
        Dictionary<string, decimal> allocations,
        Dictionary<string, string[]> errors)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            errors["allocations"] = ["Each allocation must be an object."];
            return;
        }

        foreach (var property in item.EnumerateObject())
        {
            if (property.Name is not ("channel" or "dailySpend"))
            {
                errors[$"allocations.{property.Name}"] =
                    [$"Unknown field '{property.Name}'."];
            }
        }

        string? channel = null;
        if (item.TryGetProperty("channel", out var channelElement)
            && channelElement.ValueKind == JsonValueKind.String)
        {
            channel = channelElement.GetString()?.ToLowerInvariant();
        }

        if (channel is not ("google" or "meta" or "amazon"))
        {
            errors["allocations.channel"] =
                ["channel must be google, meta, or amazon."];
            return;
        }

        if (!item.TryGetProperty("dailySpend", out var spendElement)
            || !TryParseMoney(spendElement, out var spend))
        {
            errors[$"allocations.{channel}"] =
            [
                "dailySpend must be a decimal string with at most " +
                "2 decimal places.",
            ];
            return;
        }

        if (!allocations.TryAdd(channel, spend))
        {
            errors[$"allocations.{channel}"] =
                [$"Duplicate allocation for '{channel}'."];
        }
    }

    private static bool TryParseMoney(JsonElement element, out decimal value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (string.IsNullOrWhiteSpace(text)
            || !decimal.TryParse(
                text, NumberStyles.Number, CultureInfo.InvariantCulture,
                out value))
        {
            return false;
        }

        // At most 2dp for money inputs (design §5).
        var dot = text.IndexOf('.');
        return dot < 0 || text.Length - dot - 1 <= 2;
    }

    private IActionResult ValidationProblem(
        Dictionary<string, string[]> errors) =>
        ProblemResults.Validation(
            HttpContext,
            new ValidationResult(errors.SelectMany(
                pair => pair.Value.Select(
                    message => new ValidationFailure(pair.Key, message)))));
}
