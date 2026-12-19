using AdPilot.Mcp.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Serilog;
using Serilog.Formatting.Compact;

// MCP server host (T0: minimal host only). Tools, token validation and the
// tenant-from-token rule arrive in T12 (FR-6.1/FR-6.2, mcp-design.md).
// Reachable only from the Compose network in the local runtime (port 5100).
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((_, _, config) => config
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ServiceName", "AdPilot.Mcp")
    .WriteTo.Console(new CompactJsonFormatter()));

builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

app.Run();

public partial class Program;
