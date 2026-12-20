using System.Security.Cryptography;
using AdPilot.Application.Connectors;
using AdPilot.Application.Seed;
using AdPilot.Infrastructure.Seed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdPilot.Infrastructure.Connectors;

/// <summary>
/// T5 connector/seed registration. Credential key handling mirrors
/// the T2 signing key (design §5): outside Development a missing or
/// invalid key fails startup fast; in Development an ephemeral
/// per-process key is generated (credentials then do not survive a
/// restart) and the host logs a loud warning from the returned
/// options. Key source: Connectors:CredentialEncryptionKey config or
/// ADPILOT_CREDENTIAL_ENCRYPTION_KEY environment variable, base64
/// 32 bytes (Key Vault on Azure, NFR-2).
/// </summary>
public static class ConnectorsServiceCollectionExtensions
{
    public static CredentialEncryptionOptions AddAdPilotConnectors(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var configured = configuration[
            CredentialEncryptionOptions.KeyConfigName];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = Environment.GetEnvironmentVariable(
                CredentialEncryptionOptions.KeyEnvironmentVariable);
        }

        byte[] key;
        var ephemeral = false;
        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "Connectors:CredentialEncryptionKey (or " +
                    "ADPILOT_CREDENTIAL_ENCRYPTION_KEY) must be configured " +
                    "with a base64 32-byte key outside Development " +
                    "(environment locally, Key Vault on Azure).");
            }

            key = RandomNumberGenerator.GetBytes(32);
            ephemeral = true;
        }
        else
        {
            try
            {
                key = Convert.FromBase64String(configured.Trim());
            }
            catch (FormatException)
            {
                throw new InvalidOperationException(
                    "Connectors:CredentialEncryptionKey must be base64 " +
                    "for exactly 32 bytes.");
            }

            if (key.Length != 32)
            {
                throw new InvalidOperationException(
                    "Connectors:CredentialEncryptionKey must decode to " +
                    "exactly 32 bytes (AES-256).");
            }
        }

        var options = new CredentialEncryptionOptions(key, ephemeral);
        services.AddSingleton(options);
        services.AddSingleton<ICredentialProtector, AesGcmCredentialProtector>();
        // Mock connectors (ADR-008). Fault plan defaults to no faults
        // and is not bound from config/endpoints (decision 5).
        services.AddSingleton<IChannelConnector, MockGoogleConnector>();
        services.AddSingleton<IChannelConnector, MockMetaConnector>();
        services.AddSingleton<IChannelConnector, MockAmazonConnector>();
        services.AddSingleton<IChannelConnectorFactory, ChannelConnectorFactory>();

        return options;
    }

    /// <summary>
    /// Seed registration (Api host only — the seeder needs identity/
    /// bootstrap/audit services the Worker does not carry).
    /// </summary>
    public static SeedOptions AddAdPilotSeed(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment)
    {
        var seedOptions = new SeedOptions(
            Enabled: bool.TryParse(
                configuration["Seed:Enabled"], out var enabled) && enabled,
            AllowNonDevelopment: bool.TryParse(
                configuration["Seed:AllowNonDevelopment"], out var allow)
                && allow,
            IsDevelopment: isDevelopment);
        services.AddSingleton(seedOptions);
        services.AddScoped<ISeedService, DemoSeeder>();
        return seedOptions;
    }
}
