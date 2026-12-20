using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdPilot.Application.Connectors;
using AdPilot.Application.Seed;
using AdPilot.Domain;

namespace AdPilot.Infrastructure.Connectors;

// T5 mock connectors (FR-2.3, ADR-008, design §4): three thin
// formatters over the shared deterministic generator, emitting
// platform-native shapes/units (decision 2). Credential validation is
// a stated mock simplification: any non-empty credential discovers
// exactly one account — the seeded account for seed credentials, else
// a synthetic account derived deterministically from the credential
// hash. Real validation arrives with real OAuth (FR-2.5).

public enum MockFaultKind
{
    None,
    Transient,
    RateLimited,
    Auth,
}

/// <summary>
/// Failure-simulation seam (decision 5): fail the next N calls with
/// the configured fault. Default off; test-only surface, not reachable
/// from any endpoint or config file in a deployed environment.
/// </summary>
public sealed class MockFaultPlan
{
    private int _remaining;

    public MockFaultPlan(
        MockFaultKind kind = MockFaultKind.None,
        int failNextCalls = 0,
        TimeSpan? retryAfter = null)
    {
        Kind = kind;
        _remaining = failNextCalls;
        RetryAfter = retryAfter ?? TimeSpan.FromSeconds(30);
    }

    public MockFaultKind Kind { get; }
    public TimeSpan RetryAfter { get; }

    internal void ThrowIfFaulted()
    {
        if (Kind == MockFaultKind.None)
        {
            return;
        }

        // Auth faults are permanent; transient/rate-limit count down.
        if (Kind != MockFaultKind.Auth
            && Interlocked.Decrement(ref _remaining) < 0)
        {
            return;
        }

        throw Kind switch
        {
            MockFaultKind.Auth => new ConnectorAuthException(
                "The ad platform rejected the credential (simulated)."),
            MockFaultKind.RateLimited =>
                new ConnectorRateLimitedException(RetryAfter),
            _ => new ConnectorTransientException(
                "The ad platform returned a transient error (simulated)."),
        };
    }
}

public abstract class MockChannelConnector(MockFaultPlan? faults = null)
    : IChannelConnector
{
    private readonly MockFaultPlan _faults = faults ?? new MockFaultPlan();

    public abstract Channel Channel { get; }

    public Task<IReadOnlyList<ChannelAccount>> ListAccountsAsync(
        ChannelCredential credential, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _faults.ThrowIfFaulted();
        return Task.FromResult<IReadOnlyList<ChannelAccount>>(
            [Discover(credential)]);
    }

    public Task<ChannelPage<ChannelCampaign>> ListCampaignsAsync(
        ChannelCredential credential, string externalAccountId,
        PageRequest page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _faults.ThrowIfFaulted();
        RequireOwnedAccount(credential, externalAccountId);
        var campaigns = DeterministicGenerator
            .Campaigns(Channel, externalAccountId)
            .Select(c => new ChannelCampaign(
                c.ExternalCampaignId, c.Name, c.Status, c.DailyBudget))
            .ToList();
        return Task.FromResult(Paginate(campaigns, page));
    }

    public Task<ChannelPage<RawDailyMetric>> FetchDailyMetricsAsync(
        ChannelCredential credential, string externalAccountId,
        DateOnly from, DateOnly to, PageRequest page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _faults.ThrowIfFaulted();
        var account = RequireOwnedAccount(credential, externalAccountId);
        if (from > to)
        {
            throw new ArgumentException(
                "Metric range start must not be after its end.", nameof(from));
        }

        if (to.DayNumber - from.DayNumber + 1 > 366)
        {
            throw new ArgumentException(
                "Metric range must not exceed 366 days.", nameof(to));
        }

        // The generator's window ends at the requested end date; rows
        // outside [from, to] are sliced away. Ranges reaching before
        // the 60-day history simply return what exists (mock limit,
        // design §9).
        var campaigns = DeterministicGenerator.Campaigns(Channel, externalAccountId);
        var metrics = DeterministicGenerator
            .Generate(Channel, externalAccountId, to, ct)
            .Where(d => d.Date >= from && d.Date <= to)
            .Select(d => new RawDailyMetric(
                Channel,
                campaigns[d.CampaignIndex].ExternalCampaignId,
                d.Date,
                FormatPayload(d, account.Currency)))
            .ToList();
        return Task.FromResult(Paginate(metrics, page));
    }

    protected abstract string FormatPayload(GeneratedDay day, string currency);

    private ChannelAccount Discover(ChannelCredential credential)
    {
        if (string.IsNullOrWhiteSpace(credential.Secret))
        {
            throw new ConnectorAuthException(
                "The ad platform rejected the credential.");
        }

        var seed = SeedDefinition.FindByCredential(Channel, credential.Secret);
        if (seed is not null)
        {
            return new ChannelAccount(
                seed.ExternalAccountId, seed.DisplayName, seed.Currency,
                seed.TimeZone);
        }

        // Synthetic account derived from the credential hash: the same
        // secret always discovers the same account.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{Channel}|{credential.Secret}"));
        var suffix = Convert.ToHexString(hash)[..12].ToLowerInvariant();
        return new ChannelAccount(
            $"mock-{Channel.ToString().ToLowerInvariant()}-{suffix}",
            $"Mock {Channel} account {suffix}",
            "USD",
            "UTC");
    }

    private ChannelAccount RequireOwnedAccount(
        ChannelCredential credential, string externalAccountId)
    {
        var account = Discover(credential);
        if (!string.Equals(
                account.ExternalAccountId, externalAccountId,
                StringComparison.Ordinal))
        {
            // Unknown/not-owned external id: indistinguishable auth
            // failure, no existence leak (design §7 contract suite).
            throw new ConnectorAuthException(
                "The ad platform rejected the credential for this account.");
        }

        return account;
    }

    private static ChannelPage<T> Paginate<T>(
        IReadOnlyList<T> items, PageRequest page)
    {
        if (page.PageSize <= 0)
        {
            throw new ArgumentException(
                "Page size must be positive.", nameof(page));
        }

        var offset = 0;
        if (page.PageToken is not null
            && (!int.TryParse(
                    page.PageToken, NumberStyles.None,
                    CultureInfo.InvariantCulture, out offset)
                || offset < 0))
        {
            throw new ArgumentException(
                "Page token is invalid.", nameof(page));
        }

        var slice = items.Skip(offset).Take(page.PageSize).ToList();
        var next = offset + slice.Count < items.Count
            ? (offset + slice.Count).ToString(CultureInfo.InvariantCulture)
            : null;
        return new ChannelPage<T>(slice, next);
    }
}

public sealed class MockGoogleConnector(MockFaultPlan? faults = null)
    : MockChannelConnector(faults)
{
    public override Channel Channel => Channel.Google;

    protected override string FormatPayload(GeneratedDay day, string currency) =>
        JsonSerializer.Serialize(new GoogleDailyMetricPayload(
            CostMicros: (long)decimal.Round(day.Spend * 1_000_000m),
            Impressions: day.Impressions,
            Clicks: day.Clicks,
            Conversions: day.Conversions,
            ConversionsValue: day.ConversionValue,
            Currency: currency));
}

public sealed class MockMetaConnector(MockFaultPlan? faults = null)
    : MockChannelConnector(faults)
{
    public override Channel Channel => Channel.Meta;

    protected override string FormatPayload(GeneratedDay day, string currency) =>
        JsonSerializer.Serialize(new MetaDailyMetricPayload(
            Spend: day.Spend.ToString("0.00", CultureInfo.InvariantCulture),
            Impressions: day.Impressions,
            Clicks: day.Clicks,
            Actions:
            [
                new MetaAction(
                    "offsite_conversion.fb_pixel_purchase",
                    day.Conversions.ToString(
                        "0.00", CultureInfo.InvariantCulture)),
            ],
            ActionValues:
            [
                new MetaAction(
                    "offsite_conversion.fb_pixel_purchase",
                    day.ConversionValue.ToString(
                        "0.00", CultureInfo.InvariantCulture)),
            ],
            Currency: currency));
}

public sealed class MockAmazonConnector(MockFaultPlan? faults = null)
    : MockChannelConnector(faults)
{
    public override Channel Channel => Channel.Amazon;

    protected override string FormatPayload(GeneratedDay day, string currency) =>
        JsonSerializer.Serialize(new AmazonDailyMetricPayload(
            CostCents: (long)decimal.Round(day.Spend * 100m),
            Impressions: day.Impressions,
            Clicks: day.Clicks,
            Purchases: (long)decimal.Round(day.Conversions),
            AttributedSales: day.ConversionValue,
            Currency: currency));
}

/// <summary>Registry resolving connectors by channel (design §2).</summary>
public sealed class ChannelConnectorFactory(
    IEnumerable<IChannelConnector> connectors) : IChannelConnectorFactory
{
    private readonly IReadOnlyDictionary<Channel, IChannelConnector> _byChannel =
        connectors.ToDictionary(c => c.Channel);

    public IChannelConnector For(Channel channel) =>
        _byChannel.TryGetValue(channel, out var connector)
            ? connector
            : throw new InvalidOperationException(
                $"No connector registered for channel {channel}.");
}
