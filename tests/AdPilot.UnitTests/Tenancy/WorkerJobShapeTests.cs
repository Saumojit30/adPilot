using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Tenancy;

/// <summary>
/// T3 task 2.4: the per-org job shape future Worker jobs inherit
/// (design §10) — loop organizations, fresh DI scope per org,
/// BeginOrganization before resolving the DbContext, dispose both.
/// SQLite substitute: app-layer proof only, not RLS.
/// </summary>
public sealed class WorkerJobShapeTests : IDisposable
{
    private static readonly Guid OrgA = Guid.NewGuid();
    private static readonly Guid OrgB = Guid.NewGuid();

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _services;

    public WorkerJobShapeTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlite(_connection));
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Database.EnsureCreated();
        db.Organizations.AddRange(
            new Organization { Id = OrgA, Name = "A", ReportingCurrency = "INR", CreatedUtc = DateTime.UtcNow },
            new Organization { Id = OrgB, Name = "B", ReportingCurrency = "USD", CreatedUtc = DateTime.UtcNow });
        db.SaveChanges();

        var tenantScope = _services.GetRequiredService<ITenantScope>();
        foreach (var org in new[] { OrgA, OrgB })
        {
            using var orgScope = tenantScope.BeginOrganization(org);
            db.AdAccounts.Add(new AdAccount
            {
                Id = Guid.NewGuid(),
                OrganizationId = org,
                Channel = Channel.Meta,
                ExternalAccountId = $"ext-{org}",
                DisplayName = $"Account {org}",
                Currency = "INR",
                EncryptedCredential = "ciphertext",
                Status = AdAccountStatus.Connected,
            });
            db.SaveChanges();
        }
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Per_org_job_sees_only_its_org_and_clears_after()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantScope = _services.GetRequiredService<ITenantScope>();
        var tenant = _services.GetRequiredService<ITenantContext>();

        foreach (var org in new[] { OrgA, OrgB })
        {
            using var diScope = _services.CreateScope();
            using var tenantOrgScope = tenantScope.BeginOrganization(org);
            var db = diScope.ServiceProvider
                .GetRequiredService<AdPilotDbContext>();
            var accounts = await db.AdAccounts.AsNoTracking().ToListAsync(ct);
            Assert.Single(accounts);
            Assert.Equal(org, accounts[0].OrganizationId);
        }

        Assert.Null(tenant.OrganizationId);
        using var scope = _services.CreateScope();
        var dbAfter = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        Assert.Empty(await dbAfter.AdAccounts.AsNoTracking().ToListAsync(ct));
    }
}
