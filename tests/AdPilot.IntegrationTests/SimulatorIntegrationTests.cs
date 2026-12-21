using AdPilot.Application.Analytics;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Simulations;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Analytics;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Infrastructure.Persistence;
using AdPilot.Infrastructure.Simulations;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T16 acceptance against real SQL Server + Redis (design §7/§10,
/// task 7.5): scenario cross-tenant invisibility under RLS, policy
/// predicate counts 15 FILTER / 30 BLOCK after the T16 migration,
/// simulator curve cache generation invalidation on real Redis.
/// Skips with reason where Docker is absent; CI runs them for real.
/// </summary>
public sealed class SimulatorIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    private ServiceProvider BuildServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(fixture.AppConnectionString));
        services.AddScoped<TenantScopedSql>();
        services.AddAdPilotMembershipAccess();
        services.AddAdPilotAnalytics(configuration);
        services.AddAdPilotSimulations(configuration, isDevelopment: true);
        return services.BuildServiceProvider();
    }

    private async Task<(Guid OrgId, Guid UserId, Guid ScenarioId)> SeedAsync(
        ServiceProvider services)
    {
        var orgId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var scenarioId = Guid.NewGuid();
        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var db = scope.ServiceProvider.GetRequiredService<AdPilotDbContext>();
        db.Organizations.Add(new Organization
        {
            Id = orgId, Name = $"T16 Org {orgId:N}",
            ReportingCurrency = "INR", Sensitivity = Sensitivity.Medium,
            CreatedUtc = DateTime.UtcNow,
        });
        db.AppUsers.Add(new AppUser
        {
            Id = userId, Email = $"t16-{userId:N}@example.com",
            PasswordHash = "test", DisplayName = "T16 Analyst",
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        using var orgScope = tenantScope.BeginOrganization(orgId);
        db.Memberships.Add(new Membership
        {
            UserId = userId, OrganizationId = orgId, Role = Role.Analyst,
        });
        db.BudgetSimulationScenarios.Add(new BudgetSimulationScenario
        {
            Id = scenarioId,
            OrganizationId = orgId,
            CreatedBy = userId,
            Name = "T16 scenario",
            WindowDays = 30,
            FromDate = new DateOnly(2026, 11, 21),
            ToDate = new DateOnly(2026, 12, 20),
            Currency = "INR",
            TotalDailyBudget = 1000m,
            Mode = BudgetSimulationMode.Optimize,
            ModelVersion = SimulationModel.Version,
            AllocationsJson = "[]",
            BaselineJson = "{}",
            ProjectedJson = "{}",
            WarningsJson = "[]",
            Status = BudgetSimulationScenarioStatus.Saved,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        return (orgId, userId, scenarioId);
    }

    [Fact]
    public async Task Cross_tenant_scenario_invisible_under_rls()
    {
        RequireDatabase();
        await using var services = BuildServices();
        var (orgA, _, scenarioId) = await SeedAsync(services);
        var (orgB, _, _) = await SeedAsync(services);

        using var scope = services.CreateScope();
        var tenantScope = scope.ServiceProvider
            .GetRequiredService<ITenantScope>();
        var store = scope.ServiceProvider
            .GetRequiredService<ISimulationScenarioStore>();
        using (tenantScope.BeginOrganization(orgB))
        {
            Assert.Null(await store.FindDetailAsync(scenarioId, Ct));
            var (items, _) = await store.ListAsync(null, 1, 25, Ct);
            Assert.DoesNotContain(items, i => i.Id == scenarioId);
        }

        using (tenantScope.BeginOrganization(orgA))
        {
            Assert.NotNull(await store.FindDetailAsync(scenarioId, Ct));
        }
    }

    [Fact]
    public async Task Policy_has_15_filter_30_block_predicates()
    {
        RequireDatabase();
        await using var connection =
            new SqlConnection(fixture.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        var filters = await ScalarIntAsync(
            connection,
            "SELECT COUNT(*) FROM sys.security_predicates " +
            "WHERE predicate_type_desc = 'FILTER';");
        var blocks = await ScalarIntAsync(
            connection,
            "SELECT COUNT(*) FROM sys.security_predicates " +
            "WHERE predicate_type_desc = 'BLOCK';");
        Assert.Equal(15, filters);
        Assert.Equal(30, blocks);
    }

    [Fact]
    public async Task Simulator_cache_generation_invalidation_real_redis()
    {
        var redis = await StartRedisAsync();
        if (redis is null)
        {
            return;
        }

        await using var container = redis;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Redis"] =
                    $"{container.Hostname}:{container.GetMappedPublicPort(6379)}",
            })
            .Build();
        var cache = new RedisAnalyticsCache(
            configuration, new AnalyticsCacheOptions(),
            NullLogger<RedisAnalyticsCache>.Instance);
        ISimulationCache simCache = cache;
        var org = Guid.NewGuid();
        const string canonical = "30|2026-11-21|2026-12-20|sim-v1";

        var miss = await simCache.GetAsync(org, 30, canonical, Ct);
        Assert.Null(miss.Value);
        await simCache.SetAsync(
            org, miss.Generation, 30, canonical, "CURVES", Ct);
        var hit = await simCache.GetAsync(org, 30, canonical, Ct);
        Assert.Equal("CURVES", hit.Value);

        // Sync invalidation (T7 generation increment) orphans curves.
        await cache.InvalidateAsync(org, Ct);
        var after = await simCache.GetAsync(org, 30, canonical, Ct);
        Assert.Null(after.Value);
        Assert.Equal(miss.Generation + 1, after.Generation);
    }

    private static async Task<int> ScalarIntAsync(
        SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(Ct));
    }

    private static async Task<IContainer?> StartRedisAsync()
    {
        try
        {
            var container = new ContainerBuilder("redis:7")
                .WithPortBinding(6379, true)
                .WithWaitStrategy(
                    Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379))
                .Build();
            await container.StartAsync();
            return container;
        }
        catch (Exception ex)
        {
            Assert.Skip(
                $"Redis Testcontainer unavailable ({ex.GetType().Name}: " +
                $"{ex.Message}). Requires Docker; runs in CI.");
            return null;
        }
    }
}
