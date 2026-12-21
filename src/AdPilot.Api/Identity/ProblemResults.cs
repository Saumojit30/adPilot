using System.Text.Json;
using AdPilot.Api.Diagnostics;
using AdPilot.Application.Identity;
using FluentValidation.Results;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.Identity;

/// <summary>
/// Maps use-case failures and validation errors to RFC 9457 problem
/// details with stable codes (api-contract.md conventions). No stack
/// traces, SQL, passwords or tokens ever appear in a response.
/// </summary>
public static class ProblemResults
{
    public static IActionResult FromResult<T>(HttpContext context, IdentityResult<T> result)
    {
        var problem = Base(context, result.Status, result.Code!, TitleFor(result.Code!));
        problem["detail"] = result.Detail;
        return Json(problem, result.Status);
    }

    /// <summary>Identical 404 for nonexistent and cross-tenant ids.</summary>
    public static IActionResult NotFound(HttpContext context, string detail)
    {
        var problem = Base(context, StatusCodes.Status404NotFound,
            "resource.not_found", "Not found");
        problem["detail"] = detail;
        return Json(problem, StatusCodes.Status404NotFound);
    }

    public static IActionResult Validation(HttpContext context, ValidationResult validation)
    {
        var problem = Base(context, StatusCodes.Status400BadRequest,
            "validation.failed", "Validation failed");
        problem["detail"] = "One or more fields are invalid.";
        problem["errors"] = validation.Errors
            .GroupBy(e => ToCamelCase(e.PropertyName))
            .ToDictionary(
                g => g.Key,
                g => g.Select(e => e.ErrorMessage).ToArray());
        return Json(problem, StatusCodes.Status400BadRequest);
    }

    public static async Task WriteAsync(
        HttpContext context, int status, string code, string title, string detail)
    {
        var problem = Base(context, status, code, title);
        problem["detail"] = detail;
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
    }

    private static Dictionary<string, object?> Base(
        HttpContext context, int status, string code, string title) => new()
    {
        ["type"] = $"https://adpilot.dev/problems/{code.Replace('.', '-')}",
        ["title"] = title,
        ["status"] = status,
        ["code"] = code,
        ["correlationId"] =
            context.Items.TryGetValue(CorrelationId.HeaderName, out var value)
                ? value as string
                : null,
    };

    private static IActionResult Json(Dictionary<string, object?> problem, int status) =>
        new ContentResult
        {
            Content = JsonSerializer.Serialize(problem),
            ContentType = "application/problem+json",
            StatusCode = status,
        };

    private static string TitleFor(string code) => code switch
    {
        "auth.invalid_credentials" => "Invalid credentials",
        "auth.invalid_refresh_token" => "Invalid refresh token",
        "auth.refresh_reuse_detected" => "Refresh token reuse detected",
        "auth.email_taken" => "Email already registered",
        "auth.rate_limited" => "Too many login attempts",
        "tenant.forbidden" => "Forbidden",
        "auth.forbidden" => "Forbidden",
        "invitation.not_found" => "Invitation not found",
        "invitation.already_member" => "Already a member",
        "invitation.already_pending" => "Invitation already pending",
        "invitation.already_accepted" => "Invitation already accepted",
        "invitation.already_revoked" => "Invitation already revoked",
        "invitation.expired" => "Invitation expired",
        "invitation.email_mismatch" => "Invitation email mismatch",
        "membership.last_owner" => "Last owner",
        "adaccount.credential_rejected" => "Credential rejected",
        "adaccount.already_connected" => "Ad account already connected",
        "adaccount.already_disconnected" => "Ad account already disconnected",
        "adaccount.connector_unavailable" => "Ad platform unavailable",
        "anomaly.already_dismissed" => "Alert already dismissed",
        "report.not_completed" => "Report not completed",
        "simulation.unavailable" => "Simulator unavailable",
        "simulation.infeasible_bounds" => "Infeasible bounds",
        "simulation.no_baseline_data" => "No baseline data",
        "simulation.scenario_already_decided" => "Scenario already decided",
        "validation.failed" => "Validation failed",
        "resource.not_found" => "Not found",
        _ => "Request failed",
    };

    private static string ToCamelCase(string name) =>
        string.IsNullOrEmpty(name)
            ? name
            : char.ToLowerInvariant(name[0]) + name[1..];
}
