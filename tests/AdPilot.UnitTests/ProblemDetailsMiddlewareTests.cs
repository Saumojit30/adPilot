using AdPilot.Api.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdPilot.UnitTests;

/// <summary>
/// Client-closed requests are 499, not 500 (CI 50805278599:
/// browser-aborted analytics requests logged as server errors).
/// </summary>
public sealed class ProblemDetailsMiddlewareTests
{
    [Fact]
    public async Task Client_abort_is_499_not_500()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();
        var context = new DefaultHttpContext
        {
            RequestAborted = aborted.Token,
        };
        var middleware = new ProblemDetailsExceptionMiddleware(
            _ => throw new TaskCanceledException("client gone"),
            NullLogger<ProblemDetailsExceptionMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(499, context.Response.StatusCode);
    }

    [Fact]
    public async Task Cancellation_without_client_abort_is_still_500()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ProblemDetailsExceptionMiddleware(
            _ => throw new TaskCanceledException("internal timeout"),
            NullLogger<ProblemDetailsExceptionMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(500, context.Response.StatusCode);
    }
}
