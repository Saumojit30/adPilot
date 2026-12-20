using System.Security.Cryptography;
using AdPilot.Application.Connectors;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Connectors;

/// <summary>
/// AES-256-GCM credential encryption (FR-2.1, decision 1, design
/// §5/§7): round-trip, tamper, transplant (AAD), wrong key, plaintext
/// absence, fail-fast key handling.
/// </summary>
public sealed class CredentialProtectorTests
{
    private static readonly Guid OrgA = Guid.Parse(
        "11111111-1111-1111-1111-111111111111");
    private static readonly Guid OrgB = Guid.Parse(
        "22222222-2222-2222-2222-222222222222");
    private const string Plaintext = "mock-platform-secret-token";

    private static AesGcmCredentialProtector Protector(byte[]? key = null) =>
        new(new CredentialEncryptionOptions(
            key ?? RandomNumberGenerator.GetBytes(32), IsEphemeral: false));

    [Fact]
    public void Round_trip_and_versioned_ciphertext_only()
    {
        var protector = Protector();
        var stored = protector.Protect(
            Plaintext, OrgA, Channel.Google, "seed-org-a-google");
        Assert.StartsWith("v1:", stored);
        Assert.DoesNotContain(Plaintext, stored);
        Assert.Equal(
            Plaintext,
            protector.Unprotect(stored, OrgA, Channel.Google, "seed-org-a-google"));
        // Random nonce: same plaintext encrypts differently each time.
        Assert.NotEqual(
            stored,
            protector.Protect(Plaintext, OrgA, Channel.Google, "seed-org-a-google"));
    }

    [Fact]
    public void Tampered_ciphertext_fails()
    {
        var protector = Protector();
        var stored = protector.Protect(
            Plaintext, OrgA, Channel.Google, "seed-org-a-google");
        var packed = Convert.FromBase64String(stored[3..]);
        packed[^1] ^= 0xFF;
        var tampered = "v1:" + Convert.ToBase64String(packed);
        Assert.Throws<CredentialDecryptionException>(() =>
            protector.Unprotect(tampered, OrgA, Channel.Google, "seed-org-a-google"));
    }

    [Fact]
    public void Transplanted_ciphertext_fails_aad_binding()
    {
        var protector = Protector();
        var stored = protector.Protect(
            Plaintext, OrgA, Channel.Google, "seed-org-a-google");
        // Another org, another channel, another external id: all fail.
        Assert.Throws<CredentialDecryptionException>(() =>
            protector.Unprotect(stored, OrgB, Channel.Google, "seed-org-a-google"));
        Assert.Throws<CredentialDecryptionException>(() =>
            protector.Unprotect(stored, OrgA, Channel.Meta, "seed-org-a-google"));
        Assert.Throws<CredentialDecryptionException>(() =>
            protector.Unprotect(stored, OrgA, Channel.Google, "other-account"));
    }

    [Fact]
    public void Wrong_key_and_unknown_version_fail()
    {
        var stored = Protector().Protect(
            Plaintext, OrgA, Channel.Google, "seed-org-a-google");
        Assert.Throws<CredentialDecryptionException>(() =>
            Protector().Unprotect(stored, OrgA, Channel.Google, "seed-org-a-google"));
        Assert.Throws<CredentialDecryptionException>(() =>
            Protector().Unprotect(
                "v9:" + stored[3..], OrgA, Channel.Google, "seed-org-a-google"));
        Assert.Throws<CredentialDecryptionException>(() =>
            Protector().Unprotect(
                "not-ciphertext", OrgA, Channel.Google, "seed-org-a-google"));
    }

    private static IConfiguration Config(string? key) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:CredentialEncryptionKey"] = key,
            })
            .Build();

    [Fact]
    public void Missing_key_fails_fast_outside_development()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddAdPilotConnectors(Config(null), isDevelopment: false));
    }

    [Fact]
    public void Missing_key_in_development_is_ephemeral()
    {
        var services = new ServiceCollection();
        var options = services.AddAdPilotConnectors(
            Config(null), isDevelopment: true);
        Assert.True(options.IsEphemeral);
        Assert.Equal(32, options.Key.Length);
    }

    [Fact]
    public void Invalid_key_rejected_even_in_development()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAdPilotConnectors(
                Config("not-base64!!"), isDevelopment: true));
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAdPilotConnectors(
                Config(Convert.ToBase64String(new byte[16])),
                isDevelopment: true));
    }

    [Fact]
    public void Configured_key_is_used()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var options = new ServiceCollection().AddAdPilotConnectors(
            Config(Convert.ToBase64String(key)), isDevelopment: false);
        Assert.False(options.IsEphemeral);
        Assert.Equal(key, options.Key);
    }
}
