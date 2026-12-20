using System.Security.Cryptography;
using System.Text;
using AdPilot.Application.Connectors;
using AdPilot.Domain;

namespace AdPilot.Infrastructure.Connectors;

// T5 credential encryption (FR-2.1, NFR-2, decision 1): AES-256-GCM,
// key from configuration, per-credential random 96-bit nonce, stored
// as v1:<base64(nonce|ciphertext|tag)>. AAD binds ciphertext to its
// row (OrganizationId|Channel|ExternalAccountId) so a transplanted
// ciphertext fails decryption. Threat model (design §5): protects
// against database-only disclosure, not application compromise.

/// <summary>Resolved encryption key + whether it is ephemeral (dev).</summary>
public sealed record CredentialEncryptionOptions(byte[] Key, bool IsEphemeral)
{
    public const string SectionName = "Connectors";
    public const string KeyConfigName = "Connectors:CredentialEncryptionKey";
    public const string KeyEnvironmentVariable =
        "ADPILOT_CREDENTIAL_ENCRYPTION_KEY";
}

public sealed class AesGcmCredentialProtector(CredentialEncryptionOptions options)
    : ICredentialProtector
{
    private const string VersionPrefix = "v1:";
    private const int NonceBytes = 12; // 96-bit, GCM standard
    private const int TagBytes = 16;

    public string Protect(
        string plaintext, Guid organizationId, Channel channel,
        string externalAccountId)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagBytes];
        using var aes = new AesGcm(options.Key, TagBytes);
        aes.Encrypt(
            nonce, plainBytes, cipherBytes, tag,
            Aad(organizationId, channel, externalAccountId));
        var packed = new byte[NonceBytes + cipherBytes.Length + TagBytes];
        nonce.CopyTo(packed, 0);
        cipherBytes.CopyTo(packed, NonceBytes);
        tag.CopyTo(packed, NonceBytes + cipherBytes.Length);
        return VersionPrefix + Convert.ToBase64String(packed);
    }

    public string Unprotect(
        string stored, Guid organizationId, Channel channel,
        string externalAccountId)
    {
        try
        {
            if (!stored.StartsWith(VersionPrefix, StringComparison.Ordinal))
            {
                throw new CredentialDecryptionException(
                    "Stored credential has an unknown format version.");
            }

            var packed = Convert.FromBase64String(stored[VersionPrefix.Length..]);
            if (packed.Length < NonceBytes + TagBytes)
            {
                throw new CredentialDecryptionException(
                    "Stored credential is truncated.");
            }

            var nonce = packed[..NonceBytes];
            var tag = packed[^TagBytes..];
            var cipherBytes = packed[NonceBytes..^TagBytes];
            var plainBytes = new byte[cipherBytes.Length];
            using var aes = new AesGcm(options.Key, TagBytes);
            aes.Decrypt(
                nonce, cipherBytes, tag, plainBytes,
                Aad(organizationId, channel, externalAccountId));
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (CredentialDecryptionException)
        {
            throw;
        }
        catch (Exception ex) when (
            ex is CryptographicException or FormatException)
        {
            // Wrong key / tampered / transplanted: one opaque failure,
            // no crypto detail leaks (design §5).
            throw new CredentialDecryptionException(
                "Stored credential could not be decrypted.");
        }
    }

    private static byte[] Aad(
        Guid organizationId, Channel channel, string externalAccountId) =>
        Encoding.UTF8.GetBytes(
            $"{organizationId}|{channel}|{externalAccountId}");
}
