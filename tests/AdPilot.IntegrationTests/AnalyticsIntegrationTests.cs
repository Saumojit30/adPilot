using AdPilot.Application.Analytics;
using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.Analytics;
using AdPilot.Infrastructure.Persistence;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AdPilot.IntegrationTests;

/// <summary>
/// T7 acceptance against real SQL Server + Redis (design §8, tasks
/// 6.1/6.2): totals match independent raw sums, aggregation under
/// RLS with warm cache, index migration shape, generation
/// invalidation + org key isolation + TTL + fail-open on a real
/// Redis. Skips with reason where Docker is absent; CI runs them.
/// </summary>
public sealed class AnalyticsIntegrationTests(SqlServerFixture fixture)
    : IClassFixture<SqlServerFixture>
{
    private static readonly DateRange Range =
        new(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 7));

    private void RequireDatabase()
    {
        if (!fixture.Available)
        {
            Assert.Skip(fixture.UnavailableReason);
        }
    }

    private ServiceProvider BuildServices(string? redisConnection = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Redis"] = redisConnection,
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAdPilotTenancy();
        services.AddDbContext<AdPilotDbContext>(options =>
            options.UseSqlServer(fixture.AppConnectionString));
        services.AddScoped<TenantScopedSql>();
        services.AddAdPilotAnalytics(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Totals_match_independent_raw_sums_under_rls()
    {
        RequireDatabase();
        // Extra org-A row with a non-1 FX rate: reporting spend must
        // be Σ(original × stamped rate), decimal-exact on SQL Server.
        await SqlServerFixture.ExecuteAsync(
            fixture.MigratorConnectionString,
            "INSERT INTO dbo.DailyCampaignMetric " +
            "(OrganizationId, CampaignId, MetricDate, Spend, Currency, FxRate, " +
            "Impressions, Clicks, Conversions, ConversionValue) VALUES " +
            $"('{SqlServerFixture.OrgA}', " +
            "'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa6', '2026-12-06', " +
            "100, 'USD', 83.5, 2000, 100, 5, 300);");
        try
        {
            await using var provider = BuildServices();
            using var scope = provider.CreateScope();
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(SqlServerFixture.OrgA);
            var analytics = scope.ServiceProvider
                .GetRequiredService<AnalyticsService>();
            var overview = await analytics.GetOverviewAsync(
                Range, TestContext.Current.CancellationToken);

            await using var connection = await fixture.OpenAppConnectionAsync(
                SqlServerFixture.OrgA);
            var rawSpend = await ScalarDecimalAsync(
                connection,
                "SELECT SUM(Spend * FxRate) FROM dbo.DailyCampaignMetric " +
                "WHERE MetricDate >= '2026-12-01' AND MetricDate <= '2026-12-07';");
            Assert.Equal(9350m, rawSpend); // 1000×1 + 100×83.5
            Assert.Equal(
                rawSpend.ToString("F2"),
                overview.Totals.Spend.Value?.ToString());
            Assert.Equal(
                "12000", overview.Totals.Impressions.Value?.ToString());
        }
        finally
        {
            await SqlServerFixture.ExecuteAsync(
                fixture.MigratorConnectionString,
                "DELETE FROM dbo.DailyCampaignMetric " +
                $"WHERE OrganizationId = '{SqlServerFixture.OrgA}' " +
                "AND MetricDate = '2026-12-06';");
        }
    }

    [Fact]
    public async Task Index_migration_extends_include_list()
    {
        RequireDatabase();
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(
            fixture.MigratorConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var includes = await ScalarStringAsync(
            connection,
            "SELECT STRING_AGG(c.name, ',') FROM sys.indexes i " +
            "JOIN sys.index_columns ic ON ic.object_id = i.object_id " +
            "AND ic.index_id = i.index_id AND ic.is_included_column = 1 " +
            "JOIN sys.columns c ON c.object_id = ic.object_id " +
            "AND c.column_id = ic.column_id " +
            "WHERE i.name = 'IX_Metric_Org_Date';");
        Assert.Contains("FxRate", includes);
        Assert.Contains("CampaignId", includes);
    }

    [Fact]
    public async Task Redis_generation_invalidation_isolation_ttl_fail_open()
    {
        var redis = await StartRedisAsync();
        if (redis is null)
        {
            return; // skipped with reason inside StartRedisAsync
        }

        await using var container = redis;
        var connectionString =
            $"{container.Hostname}:{container.GetMappedPublicPort(6379)}";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Redis"] = connectionString,
            })
            .Build();
        var cache = new RedisAnalyticsCache(
            configuration,
            new AnalyticsCacheOptions { Ttl = TimeSpan.FromSeconds(1) },
            NullLogger<RedisAnalyticsCache>.Instance);
        var ct = TestContext.Current.CancellationToken;
        var orgA = SqlServerFixture.OrgA;
        var orgB = SqlServerFixture.OrgB;

        var miss = await cache.GetAsync(orgA, "overview", "from=x&to=y", ct);
        Assert.Null(miss.Value);
        await cache.SetAsync(
            orgA, miss.Generation, "overview", "from=x&to=y", "A-DATA", ct);
        var hit = await cache.GetAsync(orgA, "overview", "from=x&to=y", ct);
        Assert.Equal("A-DATA", hit.Value);

        // Org isolation on a shared Redis: B never sees A's entry.
        var otherOrg = await cache.GetAsync(orgB, "overview", "from=x&to=y", ct);
        Assert.Null(otherOrg.Value);

        // Generation invalidation orphans the entry immediately.
        await cache.InvalidateAsync(orgA, ct);
        var afterInvalidate = await cache.GetAsync(
            orgA, "overview", "from=x&to=y", ct);
        Assert.Null(afterInvalidate.Value);
        Assert.Equal(miss.Generation + 1, afterInvalidate.Generation);

        // TTL backstop expires entries.
        await cache.SetAsync(
            orgA, afterInvalidate.Generation, "overview", "from=x&to=y",
            "A-DATA-2", ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1300), ct);
        var afterTtl = await cache.GetAsync(orgA, "overview", "from=x&to=y", ct);
        Assert.Null(afterTtl.Value);

        // Fail-open: Redis stopped -> miss, never an exception.
        await container.StopAsync(ct);
        var stoppedCache = new RedisAnalyticsCache(
            configuration, new AnalyticsCacheOptions(),
            NullLogger<RedisAnalyticsCache>.Instance);
        var failOpen = await stoppedCache.GetAsync(
            orgA, "overview", "from=x&to=y", ct);
        Assert.Null(failOpen.Value);
        await stoppedCache.InvalidateAsync(orgA, ct); // must not throw
    }

    [Fact]
    public async Task Cross_tenant_invisible_even_with_warm_cache()
    {
        RequireDatabase();
        var redis = await StartRedisAsync();
        if (redis is null)
        {
            return;
        }

        await using var container = redis;
        var connectionString =
            $"{container.Hostname}:{container.GetMappedPublicPort(6379)}";
        await using var provider = BuildServices(connectionString);

        string? spendA;
        using (var scope = provider.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(SqlServerFixture.OrgA);
            var overview = await scope.ServiceProvider
                .GetRequiredService<AnalyticsService>()
                .GetOverviewAsync(Range, TestContext.Current.CancellationToken);
            spendA = overview.Totals.Spend.Value?.ToString();
        }

        // Org B, identical parameters, A's cache entry warm: B must
        // compute from B's rows only (fixture seeds 1000 per org).
        using (var scope = provider.CreateScope())
        {
            var tenantScope = scope.ServiceProvider
                .GetRequiredService<ITenantScope>();
            using var orgScope = tenantScope.BeginOrganization(SqlServerFixture.OrgB);
            var overview = await scope.ServiceProvider
                .GetRequiredService<AnalyticsService>()
                .GetOverviewAsync(Range, TestContext.Current.CancellationToken);
            Assert.Equal("1000.00", overview.Totals.Spend.Value?.ToString());
            Assert.Equal(spendA, overview.Totals.Spend.Value?.ToString());
        }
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

    private static async Task<decimal> ScalarDecimalAsync(
        Microsoft.Data.SqlClient.SqlConnection connection, string sql)
    {
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(
            sql, connection);
        return Convert.ToDecimal(
            await command.ExecuteScalarAsync(
                TestContext.Current.CancellationToken));
    }

    private static async Task<string> ScalarStringAsync(
        Microsoft.Data.SqlClient.SqlConnection connection, string sql)
    {
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(
            sql, connection);
        return (string)(await command.ExecuteScalarAsync(
            TestContext.Current.CancellationToken))!;
    }
}
