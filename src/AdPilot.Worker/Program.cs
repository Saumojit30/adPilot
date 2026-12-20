using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.Connectors;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Worker;
using Serilog;
using Serilog.Formatting.Compact;

// Worker host. T3 registers persistence + tenant services; sync,
// anomaly and optimizer jobs arrive in T6/T10/T16. Job contract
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
    builder.Services.AddHostedService<WorkerHeartbeatService>();
    var host = builder.Build();
    await host.RunAsync();
}
finally
{
    await Log.CloseAndFlushAsync();
}
