using AdPilot.Application.Connectors;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Seed;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Seed;

// T5 seed generator (design §6, decision 3): data-model demo dataset,
// idempotent by natural keys, explicit per-org tenant scopes, real
// encryption path for mock credentials, production-guarded. Campaign/
// metric rows are NOT seeded — they materialize when T6 syncs.

/// <summary>Seed invocation/guard options (design §6).</summary>
public sealed record SeedOptions(
    bool Enabled,
    bool AllowNonDevelopment,
    bool IsDevelopment)
{
    public const string SectionName = "Seed";
}

public sealed class DemoSeeder(
    AdPilotDbContext db,
    IUserStore users,
    IPasswordHasher hasher,
    IMembershipBootstrap bootstrap,
    ITenantScope tenantScope,
    ICredentialProtector protector,
    IAuditWriter audit,
    SeedOptions options,
    TimeProvider clock) : ISeedService
{
    public async Task<SeedReport> RunAsync(CancellationToken ct)
    {
        // Production guard (binding, design §6): known dev passwords
        // must never reach a deployed environment. Loud refusal, not
        // a silent skip.
        if (!options.IsDevelopment && !options.AllowNonDevelopment)
        {
            throw new InvalidOperationException(
                "Refusing to seed demo data outside Development. " +
                "Set Seed:AllowNonDevelopment=true only if you really " +
                "mean to create known-password demo users here.");
        }

        var counts = new Counts();
        foreach (var seedOrg in SeedDefinition.Organizations)
        {
            await SeedOrganizationAsync(seedOrg, counts, ct);
            db.ChangeTracker.Clear();
        }

        return counts.ToReport();
    }

    private async Task SeedOrganizationAsync(
        SeedOrganization seedOrg, Counts counts, CancellationToken ct)
    {
        // Users first (not tenant-owned), idempotent by email. Existing
        // users are left untouched — passwords/roles an operator
        // changed are never reset (design §6).
        var userIds = new Dictionary<string, Guid>();
        foreach (var seedUser in seedOrg.Users)
        {
            var existing = await users.FindByEmailAsync(seedUser.Email, ct);
            if (existing is not null)
            {
                userIds[seedUser.Email] = existing.Id;
                counts.UsersExisting++;
                continue;
            }

            var user = new AppUser
            {
                Id = Guid.NewGuid(),
                Email = seedUser.Email,
                PasswordHash = hasher.Hash(SeedDefinition.DevPassword),
                DisplayName = seedUser.DisplayName,
                CreatedUtc = clock.GetUtcNow().UtcDateTime,
            };
            if (await users.AddAsync(user, ct))
            {
                counts.UsersCreated++;
            }
            else
            {
                counts.UsersExisting++;
                user = await users.FindByEmailAsync(seedUser.Email, ct)
                       ?? throw new InvalidOperationException(
                           "Seed user vanished during creation.");
            }

            userIds[seedUser.Email] = user.Id;
        }

        var ownerId = userIds[seedOrg.Owner.Email];
        var organization = await db.Organizations.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Name == seedOrg.Name, ct);
        if (organization is null)
        {
            organization = new Organization
            {
                Id = Guid.NewGuid(),
                Name = seedOrg.Name,
                ReportingCurrency = seedOrg.ReportingCurrency,
                Sensitivity = Sensitivity.Medium,
                CreatedUtc = clock.GetUtcNow().UtcDateTime,
            };
            // Same server-set-context bootstrap as T2 org creation:
            // Organization + Owner membership in one transaction.
            await bootstrap.CreateOrganizationWithOwnerAsync(
                organization, ownerId, ct);
            counts.OrganizationsCreated++;
            counts.MembershipsCreated++; // owner membership
            db.ChangeTracker.Clear();
        }
        else
        {
            counts.OrganizationsExisting++;
        }

        // Per-org tenant scope for memberships + ad accounts: EF
        // filter, SaveChanges rules and RLS session context all see a
        // normal tenant write (design §6).
        using var scope = tenantScope.BeginOrganization(
            organization.Id, ownerId, Role.Owner);

        foreach (var seedUser in seedOrg.Users)
        {
            var userId = userIds[seedUser.Email];
            var exists = await db.Memberships.AsNoTracking().AnyAsync(
                m => m.OrganizationId == organization.Id
                     && m.UserId == userId, ct);
            if (exists)
            {
                counts.MembershipsExisting++;
                continue;
            }

            db.Memberships.Add(new Membership
            {
                UserId = userId,
                OrganizationId = organization.Id,
                Role = seedUser.Role,
            });
            await db.SaveChangesAsync(ct);
            counts.MembershipsCreated++;
        }

        foreach (var seedAccount in seedOrg.AdAccounts)
        {
            var exists = await db.AdAccounts.AsNoTracking().AnyAsync(
                a => a.Channel == seedAccount.Channel
                     && a.ExternalAccountId == seedAccount.ExternalAccountId,
                ct);
            if (exists)
            {
                counts.AdAccountsExisting++;
                continue;
            }

            var account = new AdAccount
            {
                Id = Guid.NewGuid(),
                OrganizationId = organization.Id,
                Channel = seedAccount.Channel,
                ExternalAccountId = seedAccount.ExternalAccountId,
                DisplayName = seedAccount.DisplayName,
                Currency = seedAccount.Currency,
                // Real encryption path, AAD bound to this row (§5).
                EncryptedCredential = protector.Protect(
                    seedAccount.MockCredential, organization.Id,
                    seedAccount.Channel, seedAccount.ExternalAccountId),
                Status = AdAccountStatus.Connected,
                LastSyncUtc = null,
                LastError = null,
            };
            db.AdAccounts.Add(account);
            audit.Stage(AuditEntry.Create(
                organization.Id, ownerId, AuditActions.AdAccountConnected,
                account.Id.ToString(), RequestAuditContext.None,
                ("channel", seedAccount.Channel.ToString()),
                ("externalAccountId", seedAccount.ExternalAccountId),
                ("seeded", true)));
            await db.SaveChangesAsync(ct);
            counts.AdAccountsCreated++;
        }
    }

    private sealed class Counts
    {
        public int OrganizationsCreated;
        public int OrganizationsExisting;
        public int UsersCreated;
        public int UsersExisting;
        public int MembershipsCreated;
        public int MembershipsExisting;
        public int AdAccountsCreated;
        public int AdAccountsExisting;

        public SeedReport ToReport() => new(
            OrganizationsCreated, OrganizationsExisting,
            UsersCreated, UsersExisting,
            MembershipsCreated, MembershipsExisting,
            AdAccountsCreated, AdAccountsExisting);
    }
}
