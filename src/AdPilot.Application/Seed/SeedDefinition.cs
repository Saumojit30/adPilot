using AdPilot.Domain;

namespace AdPilot.Application.Seed;

// T5 seed definition (design §6, decision 3): the data-model demo
// dataset in one file. Fixed emails/names/roles/currencies/external
// ids; GUIDs are generated. Mock credentials are dev-only constants
// and are encrypted through the real protector path when seeded.
//
// Data-model ambiguity, resolved: the seed text says "Google and
// Meta; Amazon in Org A", but the seeded-anomaly table requires an
// Org B Amazon Sponsored Products campaign (conversions→0, day 57).
// The anomaly table is the acceptance criterion, so Org B carries
// Google+Amazon and Org A Google+Meta; every org still has exactly
// two accounts and all three anomalies are plantable.

/// <summary>One seeded ad account (fixed external id keys anomalies).</summary>
public sealed record SeedAdAccount(
    Channel Channel,
    string ExternalAccountId,
    string DisplayName,
    string Currency,
    string TimeZone,
    string MockCredential);

/// <summary>One seeded user + role in an org.</summary>
public sealed record SeedUser(string Email, string DisplayName, Role Role);

/// <summary>One seeded organization with users and ad accounts.</summary>
public sealed record SeedOrganization(
    string Name,
    string ReportingCurrency,
    IReadOnlyList<SeedUser> Users,
    IReadOnlyList<SeedAdAccount> AdAccounts)
{
    public SeedUser Owner => Users.First(u => u.Role == Role.Owner);
}

/// <summary>Created-vs-existing counts from one seeder run.</summary>
public sealed record SeedReport(
    int OrganizationsCreated, int OrganizationsExisting,
    int UsersCreated, int UsersExisting,
    int MembershipsCreated, int MembershipsExisting,
    int AdAccountsCreated, int AdAccountsExisting);

/// <summary>Demo dataset seeder (design §6); production-guarded.</summary>
public interface ISeedService
{
    Task<SeedReport> RunAsync(CancellationToken ct);
}

public static class SeedDefinition
{
    /// <summary>
    /// Documented dev-only password for every seeded user. The
    /// production guard (design §6) is what makes a known password
    /// acceptable; it satisfies the T2 password policy.
    /// </summary>
    public const string DevPassword = "AdPilot!Demo2026";

    public static readonly IReadOnlyList<SeedOrganization> Organizations =
    [
        new(
            "Org A", "INR",
            [new("a-owner@adpilot.local", "Org A Owner", Role.Owner)],
            [
                new(Channel.Google, "seed-org-a-google", "Org A Google Ads",
                    "INR", "Asia/Kolkata", "seed-credential-org-a-google"),
                new(Channel.Meta, "seed-org-a-meta", "Org A Meta Ads",
                    "INR", "Asia/Kolkata", "seed-credential-org-a-meta"),
            ]),
        new(
            "Org B", "USD",
            [new("b-owner@adpilot.local", "Org B Owner", Role.Owner)],
            [
                new(Channel.Google, "seed-org-b-google", "Org B Google Ads",
                    "USD", "America/New_York", "seed-credential-org-b-google"),
                new(Channel.Amazon, "seed-org-b-amazon", "Org B Amazon Ads",
                    "USD", "America/New_York", "seed-credential-org-b-amazon"),
            ]),
        new(
            "Org C", "USD",
            [
                new("c-owner@adpilot.local", "Org C Owner", Role.Owner),
                new("c-analyst@adpilot.local", "Org C Analyst", Role.Analyst),
            ],
            [
                new(Channel.Google, "seed-org-c-google", "Org C Google Ads",
                    "USD", "UTC", "seed-credential-org-c-google"),
                new(Channel.Meta, "seed-org-c-meta", "Org C Meta Ads",
                    "USD", "UTC", "seed-credential-org-c-meta"),
            ]),
    ];

    /// <summary>Seed account a mock credential owns, if it is one.</summary>
    public static SeedAdAccount? FindByCredential(Channel channel, string credential) =>
        Organizations
            .SelectMany(o => o.AdAccounts)
            .FirstOrDefault(a => a.Channel == channel
                                 && a.MockCredential == credential);
}
