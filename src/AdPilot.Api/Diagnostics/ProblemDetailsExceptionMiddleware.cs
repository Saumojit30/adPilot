using System.Text.Json;

namespace AdPilot.Api.Diagnostics;

/// <summary>
/// Unhandled exceptions become RFC 9457 problem details with a stable
/// <c>code</c> field (architecture.md section 3). No stack traces, SQL text,
/// or exception messages reach the client; detail stays generic.
/// </summary>
public sealed class ProblemDetailsExceptionMiddleware(
    RequestDelegate next, ILogger<ProblemDetailsExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            var correlationId = context.Items.TryGetValue(CorrelationId.HeaderName, out var value)
                ? value as string
                : null;
            logger.LogError(ex, "Unhandled exception for {Method} {Path}",
                context.Request.Method,
                LogRedaction.RedactPath(context.Request.Path.Value ?? string.Empty));

            if (context.Response.HasStarted)
            {
                throw;
            }

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/problem+json";
            var problem = new Dictionary<string, object?>
            {
                ["type"] = "https://adpilot.dev/problems/internal",
                ["title"] = "Internal server error",
                ["status"] = StatusCodes.Status500InternalServerError,
                ["code"] = "internal.error",
                ["detail"] = "An unexpected error occurred.",
                ["correlationId"] = correlationId,
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
        }
    }
}
