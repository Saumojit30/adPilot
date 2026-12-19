using System.Text.Json;
using AdPilot.Api.Diagnostics;
using AdPilot.Infrastructure.HealthChecks;
using AdPilot.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

// Structured JSON logs to console; every line carries ServiceName and,
// inside a request, CorrelationId (architecture.md section 3, FR-9.1/NFR-8).
builder.Host.UseSerilog((_, _, config) => config
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ServiceName", "AdPilot.Api")
    .WriteTo.Console(new CompactJsonFormatter()));

// EF Core context (app login). Registration opens no connection, so the
// host still starts with the database absent (T0 behaviour preserved).
builder.Services.AddAdPilotPersistence(builder.Configuration);
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks()
    .AddCheck<SqlServerHealthCheck>(SqlServerHealthCheck.Name, tags: ["ready"])
    .AddCheck<RedisHealthCheck>(RedisHealthCheck.Name, tags: ["ready"]);

var app = builder.Build();

// Opt-in only (Database:ApplyMigrationsOnStartup + migrator connection
// string); failure logs and startup continues, readiness reports 503.
await app.Services.ApplyMigrationsIfEnabledAsync(
    app.Configuration,
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AdPilot.Api.Migrations"));

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ProblemDetailsExceptionMiddleware>();
app.UseSerilogRequestLogging();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Liveness: process is up; no dependency checks.
app.MapHealthChecks("/api/v1/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteHealthResponse,
});

// Readiness: SQL Server and Redis reachable; 503 naming the failed dependency.
app.MapHealthChecks("/api/v1/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = WriteHealthResponse,
});

app.Run();

static async Task WriteHealthResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    var payload = new
    {
        status = report.Status.ToString(),
        checks = report.Entries.Select(entry => new
        {
            name = entry.Key,
            status = entry.Value.Status.ToString(),
            description = entry.Value.Description,
        }),
    };
    await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
}

// Exposed so integration/spec tests can host the API in-process later.
public partial class Program;
