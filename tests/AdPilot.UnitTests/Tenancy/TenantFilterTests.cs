using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.UnitTests.Tenancy;

/// <summary>
/// T3 tasks 3.2–3.4 over the SQLite substitute: EF global filter,
/// Membership union semantics, SaveChanges stamping matrix. This is
/// APP-LAYER proof only — SQLite has no RLS/session context, so
/// nothing here proves the database barrier (CI Testcontainers).
/// </summary>
public sealed class TenantFilterTests : IDisposable
{
    private static readonly Guid OrgA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OrgB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid SeedUser = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid OtherUser = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly AmbientTenantContext _tenant = new();
    private readonly AdPilotDbContext _db;

    public TenantFilterTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlite(_connection)
            .Options;
        _db = new AdPilotDbContext(options, _tenant);
        _db.Database.EnsureCreated();
        Seed();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private void Seed()
    {
        _db.Organizations.AddRange(
            new Organization { Id = OrgA, Name = "Org A", ReportingCurrency = "INR", CreatedUtc = DateTime.UtcNow },
            new Organization { Id = OrgB, Name = "Org B", ReportingCurrency = "USD", CreatedUtc = DateTime.UtcNow });
        _db.AppUsers.AddRange(
            new AppUser { Id = SeedUser, Email = "seed@example.com", PasswordHash = "h", DisplayName = "Seed", CreatedUtc = DateTime.UtcNow },
            new AppUser { Id = OtherUser, Email = "other@example.com", PasswordHash = "h", DisplayName = "Other", CreatedUtc = DateTime.UtcNow });
        _db.SaveChanges();

        using (_tenant.BeginOrganization(OrgA, SeedUser, Role.Owner))
        {
            _db.AdAccounts.Add(Account(OrgA, "A account"));
            _db.Memberships.Add(new Membership
            {
                UserId = SeedUser, OrganizationId = OrgA, Role = Role.Owner,
            });
            _db.SaveChanges();
        }

        using (_tenant.BeginOrganization(OrgB, SeedUser, Role.Analyst))
        {
            _db.AdAccounts.Add(Account(OrgB, "B account"));
            _db.Memberships.AddRange(
                new Membership { UserId = SeedUser, OrganizationId = OrgB, Role = Role.Analyst },
                new Membership { UserId = OtherUser, OrganizationId = OrgB, Role = Role.Viewer });
            _db.SaveChanges();
        }

        _db.ChangeTracker.Clear();
    }

    private static AdAccount Account(Guid org, string name) => new()
    {
        Id = Guid.NewGuid(),
        OrganizationId = org,
        Channel = Channel.Google,
        ExternalAccountId = $"ext-{name}",
        DisplayName = name,
        Currency = "INR",
        EncryptedCredential = "ciphertext",
        Status = AdAccountStatus.Connected,
    };

    [Fact]
    public void Filtered_set_equals_rls_protected_set()
    {
        var filtered = _db.Model.GetEntityTypes()
            .Where(e => e.GetDeclaredQueryFilters().Any())
            .Select(e => e.ClrType)
            .ToHashSet();
        var protectedTypes = _db.Model.GetEntityTypes()
            .Select(e => e.ClrType)
            .Where(t => typeof(ITenantOwned).IsAssignableFrom(t))
            .ToHashSet();

        Assert.Equal(15, protectedTypes.Count); // T16 added BudgetSimulationScenario
        Assert.Equal(protectedTypes, filtered);
    }

    [Fact]
    public async Task Org_only_entities_invisible_across_tenants_and_without_context()
    {
        var ct = TestContext.Current.CancellationToken;
        using (_tenant.BeginOrganization(OrgA))
        {
            var accounts = await _db.AdAccounts.AsNoTracking().ToListAsync(ct);
            Assert.Single(accounts);
            Assert.Equal(OrgA, accounts[0].OrganizationId);
        }

        // Same DbContext, new ambient state: filter value is a query
        // parameter, not baked into the cached model (design §2).
        using (_tenant.BeginOrganization(OrgB))
        {
            var accounts = await _db.AdAccounts.AsNoTracking().ToListAsync(ct);
            Assert.Single(accounts);
            Assert.Equal(OrgB, accounts[0].OrganizationId);
        }

        Assert.Empty(await _db.AdAccounts.AsNoTracking().ToListAsync(ct));
    }

    [Fact]
    public async Task Membership_union_semantics_match_dual_predicate()
    {
        var ct = TestContext.Current.CancellationToken;

        using (_tenant.BeginUser(SeedUser))
        {
            // Own memberships across orgs, nobody else's.
            var rows = await _db.Memberships.AsNoTracking().ToListAsync(ct);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal(SeedUser, r.UserId));
        }

        using (_tenant.BeginOrganization(OrgB))
        {
            var rows = await _db.Memberships.AsNoTracking().ToListAsync(ct);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal(OrgB, r.OrganizationId));
        }

        using (_tenant.BeginOrganization(OrgA, SeedUser, Role.Owner))
        {
            // Union: Org A members + caller's own Org B row.
            var rows = await _db.Memberships.AsNoTracking().ToListAsync(ct);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, r => r.OrganizationId == OrgB && r.UserId == SeedUser);
            Assert.DoesNotContain(rows, r => r.UserId == OtherUser);
        }

        Assert.Empty(await _db.Memberships.AsNoTracking().ToListAsync(ct));
    }

    [Fact]
    public void SaveChanges_stamps_empty_organization_from_context()
    {
        using (_tenant.BeginOrganization(OrgA))
        {
            var account = Account(Guid.Empty, "stamped");
            _db.AdAccounts.Add(account);
            _db.SaveChanges();
            Assert.Equal(OrgA, account.OrganizationId);
        }
    }

    [Fact]
    public void SaveChanges_accepts_preset_matching_context()
    {
        using (_tenant.BeginOrganization(OrgA))
        {
            _db.AdAccounts.Add(Account(OrgA, "preset-match"));
            _db.SaveChanges();
        }
    }

    [Fact]
    public void SaveChanges_rejects_preset_mismatch()
    {
        using (_tenant.BeginOrganization(OrgA))
        {
            _db.AdAccounts.Add(Account(OrgB, "cross-tenant"));
            Assert.Throws<TenantMismatchException>(() => _db.SaveChanges());
        }
    }

    [Fact]
    public void SaveChanges_without_context_throws()
    {
        _db.AdAccounts.Add(Account(OrgA, "no-context"));
        Assert.Throws<TenantContextMissingException>(() => _db.SaveChanges());
    }

    [Fact]
    public void SaveChanges_stamping_without_context_throws()
    {
        _db.AdAccounts.Add(Account(Guid.Empty, "no-context-stamp"));
        Assert.Throws<TenantContextMissingException>(() => _db.SaveChanges());
    }

    [Fact]
    public async Task SaveChanges_rejects_moving_row_between_tenants()
    {
        var ct = TestContext.Current.CancellationToken;
        using (_tenant.BeginOrganization(OrgA))
        {
            var account = await _db.AdAccounts.FirstAsync(ct);
            account.OrganizationId = OrgB;
            Assert.Throws<TenantMismatchException>(() => _db.SaveChanges());
        }
    }

    [Fact]
    public async Task SaveChanges_rejects_modifying_other_tenants_row()
    {
        var ct = TestContext.Current.CancellationToken;
        AdAccount account;
        using (_tenant.BeginOrganization(OrgB))
        {
            account = await _db.AdAccounts.AsNoTracking().FirstAsync(ct);
        }

        // Tracked-entity write the filter never saw: attach under Org A.
        using (_tenant.BeginOrganization(OrgA))
        {
            account.DisplayName = "tampered";
            _db.AdAccounts.Attach(account);
            _db.Entry(account).State = EntityState.Modified;
            Assert.Throws<TenantMismatchException>(() => _db.SaveChanges());
        }
    }

    [Fact]
    public async Task SaveChanges_rejects_deleting_other_tenants_row()
    {
        var ct = TestContext.Current.CancellationToken;
        AdAccount account;
        using (_tenant.BeginOrganization(OrgB))
        {
            account = await _db.AdAccounts.AsNoTracking().FirstAsync(ct);
        }

        using (_tenant.BeginOrganization(OrgA))
        {
            _db.AdAccounts.Attach(account);
            _db.AdAccounts.Remove(account);
            Assert.Throws<TenantMismatchException>(() => _db.SaveChanges());
        }
    }

    [Fact]
    public void Membership_write_under_user_only_scope_throws()
    {
        using (_tenant.BeginUser(OtherUser))
        {
            _db.Memberships.Add(new Membership
            {
                UserId = OtherUser, OrganizationId = OrgA, Role = Role.Owner,
            });
            // User context alone must never write a membership
            // (mirrors org-only BLOCK predicate, ADR-009).
            Assert.Throws<TenantContextMissingException>(() => _db.SaveChanges());
        }
    }

    [Fact]
    public async Task Job_scope_disposed_leaves_zero_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        using (_tenant.BeginOrganization(OrgA))
        {
            Assert.Single(await _db.AdAccounts.AsNoTracking().ToListAsync(ct));
        }

        Assert.Empty(await _db.AdAccounts.AsNoTracking().ToListAsync(ct));
    }
}
