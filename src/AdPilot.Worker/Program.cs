using AdPilot.Worker;
using Serilog;
using Serilog.Formatting.Compact;

// Worker host (T0: minimal host only). Sync, anomaly and optimizer jobs
// arrive in T6/T10/T16; they will set the tenant context explicitly per
// organization (architecture.md section 3).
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
    builder.Services.AddHostedService<WorkerHeartbeatService>();
    var host = builder.Build();
    await host.RunAsync();
}
finally
{
    await Log.CloseAndFlushAsync();
}
