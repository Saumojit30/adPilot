using System.Text.Json.Serialization;
using AdPilot.Domain;

namespace AdPilot.Application.Connectors;

// T5 connector contract (FR-2.2, design §2/§3). One interface per
// channel; implementations return platform-shaped raw records and know
// nothing about tenants. Canonical/unified schema begins in T6's
// normalizer — Google cost stays in micros here (US-3).

/// <summary>
/// Opaque decrypted platform credential. ToString is redacted so
/// accidental interpolation/logging cannot leak it (design §2).
/// </summary>
public sealed class ChannelCredential(string secret)
{
    public string Secret { get; } = secret;

    public override string ToString() => "ChannelCredential([redacted])";
}

/// <summary>Account as discovered on the platform (design §3).</summary>
public sealed record ChannelAccount(
    string ExternalAccountId,
    string DisplayName,
    string Currency,
    string TimeZone);

/// <summary>Campaign as listed on the platform; upsert is T6.</summary>
public sealed record ChannelCampaign(
    string ExternalCampaignId,
    string Name,
    CampaignStatus Status,
    decimal? DailyBudget);

/// <summary>Pagination request; PageToken is opaque to callers.</summary>
public sealed record PageRequest(string? PageToken = null, int PageSize = 100);

/// <summary>One page plus the token for the next page, if any.</summary>
public sealed record ChannelPage<T>(IReadOnlyList<T> Items, string? NextPageToken);

/// <summary>
/// One campaign-day in platform-native shape. PayloadJson is the typed
/// per-platform DTO serialized with platform field names/units — the
/// exact bytes T6 stores in RawIngestion for replay (design §3).
/// </summary>
public sealed record RawDailyMetric(
    Channel Channel,
    string ExternalCampaignId,
    DateOnly Date,
    string PayloadJson);

/// <summary>Google Ads daily row: cost in micros (US-3).</summary>
public sealed record GoogleDailyMetricPayload(
    [property: JsonPropertyName("cost_micros")] long CostMicros,
    [property: JsonPropertyName("impressions")] long Impressions,
    [property: JsonPropertyName("clicks")] long Clicks,
    [property: JsonPropertyName("conversions")] decimal Conversions,
    [property: JsonPropertyName("conversions_value")] decimal ConversionsValue,
    [property: JsonPropertyName("currency")] string Currency);

/// <summary>One Meta action entry; conversions hide in this list.</summary>
public sealed record MetaAction(
    [property: JsonPropertyName("action_type")] string ActionType,
    [property: JsonPropertyName("value")] string Value);

/// <summary>Meta daily row: decimal spend string + actions arrays.</summary>
public sealed record MetaDailyMetricPayload(
    [property: JsonPropertyName("spend")] string Spend,
    [property: JsonPropertyName("impressions")] long Impressions,
    [property: JsonPropertyName("clicks")] long Clicks,
    [property: JsonPropertyName("actions")] IReadOnlyList<MetaAction> Actions,
    [property: JsonPropertyName("action_values")] IReadOnlyList<MetaAction> ActionValues,
    [property: JsonPropertyName("currency")] string Currency);

/// <summary>Amazon Ads daily row: cost in cents, integer purchases.</summary>
public sealed record AmazonDailyMetricPayload(
    [property: JsonPropertyName("cost")] long CostCents,
    [property: JsonPropertyName("impressions")] long Impressions,
    [property: JsonPropertyName("clicks")] long Clicks,
    [property: JsonPropertyName("purchases")] long Purchases,
    [property: JsonPropertyName("attributed_sales")] decimal AttributedSales,
    [property: JsonPropertyName("currency")] string Currency);

/// <summary>Base for expected platform failures (design §2 taxonomy).</summary>
public abstract class ConnectorException(string message) : Exception(message);

/// <summary>Permanent: the platform rejected the credential.</summary>
public sealed class ConnectorAuthException(string message)
    : ConnectorException(message);

/// <summary>Rate limited; T6 backoff honours RetryAfter (FR-3.5).</summary>
public sealed class ConnectorRateLimitedException(TimeSpan retryAfter)
    : ConnectorException("The ad platform rate-limited the request.")
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>Retryable platform failure (5xx, timeout, network).</summary>
public sealed class ConnectorTransientException(string message)
    : ConnectorException(message);

/// <summary>
/// The one connector contract (FR-2.2). Async + cancellation
/// everywhere, pagination from day one, inclusive DateOnly ranges,
/// typed errors only, no tenant knowledge.
/// </summary>
public interface IChannelConnector
{
    Channel Channel { get; }

    /// <summary>Accounts the credential owns (unpaged; design §2).</summary>
    Task<IReadOnlyList<ChannelAccount>> ListAccountsAsync(
        ChannelCredential credential, CancellationToken ct);

    Task<ChannelPage<ChannelCampaign>> ListCampaignsAsync(
        ChannelCredential credential, string externalAccountId,
        PageRequest page, CancellationToken ct);

    /// <summary>Inclusive range, account-local dates (design §2).</summary>
    Task<ChannelPage<RawDailyMetric>> FetchDailyMetricsAsync(
        ChannelCredential credential, string externalAccountId,
        DateOnly from, DateOnly to, PageRequest page, CancellationToken ct);
}

/// <summary>Resolves the connector for a channel (design §2).</summary>
public interface IChannelConnectorFactory
{
    IChannelConnector For(Channel channel);
}

/// <summary>
/// Credential encryption at rest (FR-2.1, decision 1: AES-256-GCM,
/// ciphertext bound to the account row). Protect returns the stored
/// v1: format; Unprotect throws CredentialDecryptionException on
/// tamper/transplant/wrong key — never returns garbage.
/// </summary>
public interface ICredentialProtector
{
    string Protect(
        string plaintext, Guid organizationId, Channel channel,
        string externalAccountId);

    string Unprotect(
        string stored, Guid organizationId, Channel channel,
        string externalAccountId);
}

/// <summary>Decrypt failure: wrong key, tampered or transplanted row.</summary>
public sealed class CredentialDecryptionException(string message)
    : Exception(message);
