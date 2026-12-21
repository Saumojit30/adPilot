using System.Security.Cryptography;
using AdPilot.Application.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdPilot.Infrastructure.Mcp;

/// <summary>
/// T12 MCP registrations (design §2/§8): report-token service, tool
/// dispatcher, guards, recommendation store. Signing key fails fast
/// outside Development; in Development an ephemeral per-process key
/// is generated with a loud warning at the host (mirrors
/// Auth:SigningKey handling).
///
/// T14 minting point (design §3): the Worker is the only minter and
/// registers <see cref="AddAdPilotReportTokens"/> only — the signing
/// key never enters the Api host, and the Worker does not serve
/// tools. Only the Mcp host validates and serves tools.
/// </summary>
public static class McpServiceCollectionExtensions
{
    /// <summary>
    /// Options + report-token service only (Worker minting, T14).
    /// Same fail-fast/ephemeral key rule as the Mcp host.
    /// </summary>
    public static McpOptions AddAdPilotReportTokens(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var options = BindOptions(configuration, isDevelopment);
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IReportTokenService, ReportTokenService>();
        return options;
    }

    public static McpOptions AddAdPilotMcp(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var options = services.AddAdPilotReportTokens(
            configuration, isDevelopment);
        services.AddSingleton<McpRateLimiter>();
        services.AddSingleton<McpToolCallSequencer>();
        services.AddScoped<IRecommendationStore, EfRecommendationStore>();
        services.AddScoped<McpToolService>();
        return options;
    }

    private static McpOptions BindOptions(
        IConfiguration configuration, bool isDevelopment)
    {
        var options = new McpOptions();
        configuration.GetSection(McpOptions.SectionName).Bind(options);
        if (options.RateLimitPerMinute <= 0)
        {
            options.RateLimitPerMinute = 60;
        }

        if (string.IsNullOrWhiteSpace(options.SigningKey)
            || options.SigningKey.Length < 32)
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "Mcp:SigningKey must be configured with at least 32 " +
                    "characters (environment locally, Key Vault on Azure). " +
                    "It is shared only between the Worker and Mcp hosts.");
            }

            options.SigningKey = Convert.ToBase64String(
                RandomNumberGenerator.GetBytes(48));
            options.IsEphemeral = true;
        }

        return options;
    }
}
