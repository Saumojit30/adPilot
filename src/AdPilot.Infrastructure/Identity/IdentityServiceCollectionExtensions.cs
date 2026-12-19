using System.Security.Cryptography;
using AdPilot.Application.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.Infrastructure.Identity;

public static class IdentityServiceCollectionExtensions
{
    /// <summary>
    /// Identity implementations + AuthOptions. Fails fast when the
    /// signing key is missing/short outside Development (design.md §3);
    /// in Development an ephemeral per-process key is generated so the
    /// host still runs locally with no committed secret (tokens simply
    /// do not survive a restart).
    /// </summary>
    public static AuthOptions AddAdPilotIdentity(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var options = new AuthOptions();
        configuration.GetSection(AuthOptions.SectionName).Bind(options);
        if (string.IsNullOrWhiteSpace(options.SigningKey) ||
            options.SigningKey.Length < 32)
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "Auth:SigningKey must be configured with at least 32 characters " +
                    "(user-secrets/environment locally, Key Vault on Azure).");
            }

            options.SigningKey = Convert.ToBase64String(
                RandomNumberGenerator.GetBytes(48));
        }

        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordHasher, FrameworkPasswordHasher>();
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddScoped<IUserStore, EfUserStore>();
        services.AddScoped<IRefreshTokenStore, EfRefreshTokenStore>();
        services.AddScoped<IMembershipBootstrap, MembershipBootstrapQueries>();
        return options;
    }
}
