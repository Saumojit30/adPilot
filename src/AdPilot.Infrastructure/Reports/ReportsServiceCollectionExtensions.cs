using System.Globalization;
using AdPilot.Application.Reports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdPilot.Infrastructure.Reports;

/// <summary>
/// T14 registration (design §1/§3/§8). Api registers the store +
/// read/queue use cases only — it never calls the ai-service and
/// never holds the MCP signing key. Worker additionally registers
/// the generation scheduler/executor and the ai-service client
/// (sole minter + sole client). Config: Reports:Enabled (default
/// true), Reports:TickSeconds (default 10), AiService:BaseUrl.
/// </summary>
public static class ReportsServiceCollectionExtensions
{
    public static IServiceCollection AddAdPilotReports(
        this IServiceCollection services,
        IConfiguration configuration,
        bool registerGeneration = false)
    {
        var defaults = new ReportOptions();
        services.AddSingleton(defaults with
        {
            Enabled = bool.TryParse(
                configuration["Reports:Enabled"], out var enabled)
                ? enabled
                : defaults.Enabled,
            TickInterval = TimeSpan.FromSeconds(
                int.TryParse(
                    configuration["Reports:TickSeconds"],
                    NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var tickSeconds) && tickSeconds > 0
                    ? tickSeconds
                    : (int)defaults.TickInterval.TotalSeconds),
            AiServiceBaseUrl =
                configuration["AiService:BaseUrl"] is { Length: > 0 } baseUrl
                    ? baseUrl
                    : defaults.AiServiceBaseUrl,
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IReportStore, EfReportStore>();
        services.AddScoped<QueueReport>();
        services.AddScoped<ListReports>();
        services.AddScoped<GetReport>();
        services.AddScoped<ListReportToolCalls>();
        services.AddScoped<ExportReport>();

        if (registerGeneration)
        {
            // One pooled HttpClient for the single internal
            // ai-service; no IHttpClientFactory package needed.
            services.AddSingleton(provider =>
            {
                var options = provider.GetRequiredService<ReportOptions>();
                return new HttpClient(new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                })
                {
                    Timeout = options.AiServiceTimeout,
                };
            });
            services.AddScoped<IAiReportClient, HttpAiReportClient>();
            services.AddScoped<ReportGenerator>();
            services.AddSingleton<ReportGenerationScheduler>();
        }

        return services;
    }
}
