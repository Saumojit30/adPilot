using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.RateLimiting;
using AdPilot.Application.Identity;

namespace AdPilot.Api.Identity;

/// <summary>
/// Login rate limiting (design.md §6): fixed window, default
/// 5 attempts/minute partitioned by IP+email, on POST /auth/login only.
/// Excess attempts get 429 auth.rate_limited problem details.
/// </summary>
public sealed class LoginRateLimitMiddleware(RequestDelegate next, AuthOptions options)
{
    private readonly ConcurrentDictionary<string, FixedWindowRateLimiter> _limiters = new();

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsLoginRequest(context))
        {
            await next(context);
            return;
        }

        var email = await ReadEmailAsync(context);
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var limiter = _limiters.GetOrAdd(
            $"{ip}|{email}",
            _ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.LoginRateLimitPermitLimit,
                Window = TimeSpan.FromSeconds(options.LoginRateLimitWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

        using var lease = limiter.AttemptAcquire();
        if (!lease.IsAcquired)
        {
            await ProblemResults.WriteAsync(
                context,
                StatusCodes.Status429TooManyRequests,
                "auth.rate_limited",
                "Too many login attempts",
                "Too many login attempts. Try again later.");
            return;
        }

        await next(context);
    }

    private static bool IsLoginRequest(HttpContext context) =>
        HttpMethods.IsPost(context.Request.Method) &&
        context.Request.Path.Equals(
            "/api/v1/auth/login", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> ReadEmailAsync(HttpContext context)
    {
        context.Request.EnableBuffering();
        using var reader = new StreamReader(
            context.Request.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        context.Request.Body.Position = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("email", out var email)
                ? (email.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}
