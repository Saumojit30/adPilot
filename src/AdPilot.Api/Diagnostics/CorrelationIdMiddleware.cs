using Serilog.Context;

namespace AdPilot.Api.Diagnostics;

/// <summary>
/// Reads X-Correlation-Id (or creates one), returns it on every response, and
/// pushes it into the Serilog log context so every log line for the request
/// carries the same CorrelationId (architecture.md section 3, NFR-8).
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = CorrelationId.Resolve(
            context.Request.Headers[CorrelationId.HeaderName].FirstOrDefault());
        context.Items[CorrelationId.HeaderName] = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[CorrelationId.HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            await next(context);
        }
    }
}
