using AdPilot.Application.Simulations;
using AdPilot.Infrastructure.Analytics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdPilot.Infrastructure.Simulations;

/// <summary>
/// T16 simulator registration (Api only, design §9): history store,
/// scenario store, ai-service math client, and the curve cache
/// (shared Redis singleton from T7 analytics registration, which
/// must run first). Config: AiService:BaseUrl,
/// AiService:ServiceToken (fail-fast outside Development).
/// The Api still never holds Mcp:SigningKey and never calls
/// /generate; Worker remains sole report minter/client.
/// </summary>
public static class SimulationsServiceCollectionExtensions
{
    public static IServiceCollection AddAdPilotSimulations(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var defaults = new SimulationOptions();
        var options = defaults with
        {
            AiServiceBaseUrl =
                configuration["AiService:BaseUrl"] is { Length: > 0 } baseUrl
                    ? baseUrl
                    : defaults.AiServiceBaseUrl,
            ServiceToken = configuration["AiService:ServiceToken"]
                ?? string.Empty,
        };
        if (!isDevelopment && string.IsNullOrWhiteSpace(options.ServiceToken))
        {
            throw new InvalidOperationException(
                "AiService:ServiceToken is required outside Development " +
                "(T16 simulator caller auth).");
        }

        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ISimulationHistoryStore, SqlSimulationHistoryStore>();
        services.AddScoped<ISimulationScenarioStore, EfSimulationScenarioStore>();
        services.AddSingleton<ISimulationCache>(
            sp => sp.GetRequiredService<RedisAnalyticsCache>());
        // One pooled HttpClient for the single internal ai-service.
        services.AddSingleton(provider =>
        {
            var simulationOptions =
                provider.GetRequiredService<SimulationOptions>();
            return new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            {
                Timeout = simulationOptions.AiServiceTimeout,
            };
        });
        services.AddScoped<IAiSimulationClient, HttpAiSimulationClient>();
        services.AddScoped<SimulationService>();
        return services;
    }
}
