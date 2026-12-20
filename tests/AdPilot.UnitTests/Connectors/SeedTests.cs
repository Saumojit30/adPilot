using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.AdAccounts;
using AdPilot.Application.Seed;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Infrastructure.Seed;
using AdPilot.UnitTests.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdPilot.UnitTests.Connectors;

/// <summary>
/// T5 seed generator (design §6/§7) on the SQLite substitute:
/// idempotent rerun, production guard, seeded login + org isolation.
/// Real SQL Server seed path is CI Testcontainers.
/// </summary>
public sealed class SeedTests : IClassFixture<SqliteSubstituteApiFactory>
{
    private readonly SqliteSubstituteApiFactory _factory;
    private readonly HttpClient _client;

    public SeedTests(SqliteSubstituteApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseCreated();
        _client = factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<SeedReport> SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var seeder = scope.ServiceProvider.GetRequiredService<ISeedService>();
        return await seeder.RunAsync(Ct);
    }

    [Fact]
    public async Task Seed_twice_counts_unchanged()
    {
        // Class fixture DB is shared with the login test, which may
        // seed first; the idempotency claim is about the second run.
        await SeedAsync();

        var second = await SeedAsync();
        Assert.Equal(0, second.OrganizationsCreated);
        Assert.Equal(3, second.OrganizationsExisting);
        Assert.Equal(0, second.UsersCreated);
        Assert.Equal(0, second.MembershipsCreated);
        Assert.Equal(0, second.AdAccountsCreated);
        Assert.Equal(6, second.AdAccountsExisting);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        Assert.Equal(3, await db.Organizations.CountAsync(Ct));
        Assert.Equal(4, await db.AppUsers.CountAsync(Ct));
        // No campaign/metric rows seeded (T6 sync materializes them).
        Assert.Equal(0, await db.Campaigns.CountAsync(Ct));
        Assert.Equal(0, await db.DailyCampaignMetrics.CountAsync(Ct));
    }

    [Fact]
    public async Task Seeded_users_login_and_see_only_their_org_accounts()
    {
        await SeedAsync();

        var login = await _client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { email = "a-owner@adpilot.local", password = SeedDefinition.DevPassword },
            Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginJson = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(Ct));
        var token = loginJson.RootElement.GetProperty("accessToken").GetString()!;
        Assert.Equal("Org A", loginJson.RootElement
            .GetProperty("activeOrganization").GetProperty("name").GetString());

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/ad-accounts");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("seed-org-a-google", body);
        Assert.Contains("seed-org-a-meta", body);
        Assert.DoesNotContain("seed-org-b-amazon", body);
        Assert.DoesNotContain("seed-credential", body);
    }

    [Fact]
    public async Task Production_guard_refuses_without_override()
    {
        using var scope = _factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var guarded = new DemoSeeder(
            sp.GetRequiredService<AdPilotDbContext>(),
            sp.GetRequiredService<AdPilot.Application.Identity.IUserStore>(),
            sp.GetRequiredService<AdPilot.Application.Identity.IPasswordHasher>(),
            sp.GetRequiredService<AdPilot.Application.Identity.IMembershipBootstrap>(),
            sp.GetRequiredService<AdPilot.Application.Tenancy.ITenantScope>(),
            sp.GetRequiredService<AdPilot.Application.Connectors.ICredentialProtector>(),
            sp.GetRequiredService<AdPilot.Application.MembershipAccess.IAuditWriter>(),
            new SeedOptions(
                Enabled: true, AllowNonDevelopment: false, IsDevelopment: false),
            TimeProvider.System);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => guarded.RunAsync(Ct));
        Assert.Contains("Refusing to seed", ex.Message);
    }

    [Fact]
    public void AdAccount_dto_has_no_credential_member()
    {
        var properties = typeof(AdAccountDto).GetProperties()
            .Select(p => p.Name).ToList();
        Assert.DoesNotContain(properties,
            name => name.Contains("Credential", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Generator_sources_have_no_forbidden_nondeterminism()
    {
        var root = ArchitectureRules.FindRepoRoot();
        var files = Directory.EnumerateFiles(
                Path.Combine(root, "src", "AdPilot.Infrastructure", "Connectors"),
                "*.cs")
            .Select(File.ReadAllText)
            .ToList();
        Assert.NotEmpty(files);
        Assert.All(files, content =>
        {
            Assert.DoesNotContain(".GetHashCode()", content);
            Assert.DoesNotContain("new Random", content);
            Assert.DoesNotContain("DateTime.UtcNow", content);
            Assert.DoesNotContain("DateTime.Now", content);
            Assert.DoesNotContain("IgnoreQueryFilters", content);
        });
    }
}
