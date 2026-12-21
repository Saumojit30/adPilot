using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.Analytics;
using AdPilot.Infrastructure.Anomalies;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.Ingestion;
using AdPilot.Infrastructure.Mcp;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Reports;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Worker;
using Serilog;
using Serilog.Formatting.Compact;

// Worker host. T6 adds the sync loop (anomaly/optimizer jobs arrive
// in T10/T16). Job contract
// (design §10): loop organizations, fresh DI scope per org,
// BeginOrganization(orgId) before resolving the DbContext, dispose
// both per iteration — proven by the per-org job-shape unit test.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ServiceName", "AdPilot.Worker")
    .WriteTo.Console(new CompactJsonFormatter())
    .CreateLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddSerilog();
    builder.Services.AddAdPilotTenancy();
    builder.Services.AddAdPilotPersistence(builder.Configuration);
    // T5 connectors + credential protector for the T6 sync worker;
    // same fail-fast key rule as the Api.
    var credentialOptions = builder.Services.AddAdPilotConnectors(
        builder.Configuration, builder.Environment.IsDevelopment());
    if (credentialOptions.IsEphemeral)
    {
        Log.Warning(
            "No credential encryption key configured: ephemeral " +
            "Development key; stored credentials will not decrypt " +
            "across restarts or hosts.");
    }
    // Audit writer for sync lifecycle rows (fail-closed, T4 rule).
    builder.Services.AddAdPilotMembershipAccess();
    builder.Services.AddAdPilotIngestion(builder.Configuration);
    // T7: sync success invalidates cached analytics aggregates.
    builder.Services.AddAdPilotAnalytics(builder.Configuration);
    // T10: post-sync anomaly evaluation + hourly sweep in the tick.
    builder.Services.AddAdPilotAnomalies(builder.Configuration);
    // T14 report generation: Worker is the sole report-token minter
    // (Mcp:SigningKey fail-fast outside Development, ephemeral dev
    // key with loud warning) and sole ai-service client. The Api
    // holds neither (design §1/§3).
    var mcpOptions = builder.Services.AddAdPilotReportTokens(
        builder.Configuration, builder.Environment.IsDevelopment());
    if (mcpOptions.IsEphemeral)
    {
        Log.Warning(
            "No Mcp:SigningKey configured: ephemeral Development key; " +
            "report tokens minted here will be rejected by the Mcp " +
            "host. Set Mcp__SigningKey to the same value on Worker " +
            "and Mcp hosts.");
    }
    builder.Services.AddAdPilotReports(
        builder.Configuration, registerGeneration: true);
    builder.Services.AddHostedService<SyncWorkerService>();
    builder.Services.AddHostedService<ReportWorkerService>();
    var host = builder.Build();
    await host.RunAsync();
}
finally
{
    await Log.CloseAndFlushAsync();
}
