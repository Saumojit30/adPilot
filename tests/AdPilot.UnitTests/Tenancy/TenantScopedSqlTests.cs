using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.Persistence;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AdPilot.UnitTests.Tenancy;

/// <summary>
/// T3 task 5.1: TenantScopedSql rejection rules (design §6). Every
/// case throws before execution; the real-query proof is CI-only
/// (Testcontainers), since SQLite has no RLS to backstop it.
/// </summary>
public sealed class TenantScopedSqlTests : IDisposable
{
    private static readonly Guid OrgA = Guid.NewGuid();
    private const string ScopedSql =
        "SELECT Id FROM dbo.AdAccount WHERE OrganizationId = @OrganizationId";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly AmbientTenantContext _tenant = new();
    private readonly AdPilotDbContext _db;
    private readonly TenantScopedSql _sql;

    public TenantScopedSqlTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlite(_connection)
            .Options;
        _db = new AdPilotDbContext(options, _tenant);
        _sql = new TenantScopedSql(_db, _tenant);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Sql_without_organization_predicate_is_rejected()
    {
        using (_tenant.BeginOrganization(OrgA))
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _sql.QueryAsync<Guid>("SELECT Id FROM dbo.AdAccount",
                    ct: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Caller_supplied_organization_parameter_is_rejected()
    {
        using (_tenant.BeginOrganization(OrgA))
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _sql.QueryAsync<Guid>(ScopedSql,
                    new { OrganizationId = Guid.NewGuid() },
                    TestContext.Current.CancellationToken));

            var dynamic = new DynamicParameters();
            dynamic.Add("@organizationId", Guid.NewGuid());
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _sql.QueryAsync<Guid>(ScopedSql, dynamic,
                    TestContext.Current.CancellationToken));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                _sql.QueryAsync<Guid>(ScopedSql,
                    new Dictionary<string, object?>
                    {
                        ["OrganizationId"] = Guid.NewGuid(),
                    },
                    TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task No_tenant_context_is_rejected()
    {
        await Assert.ThrowsAsync<TenantContextMissingException>(() =>
            _sql.QueryAsync<Guid>(ScopedSql,
                ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task User_only_scope_is_rejected()
    {
        using (_tenant.BeginUser(Guid.NewGuid()))
        {
            await Assert.ThrowsAsync<TenantContextMissingException>(() =>
                _sql.QueryAsync<Guid>(ScopedSql,
                    ct: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Token_inside_longer_parameter_name_does_not_count()
    {
        using (_tenant.BeginOrganization(OrgA))
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                _sql.QueryAsync<Guid>(
                    "SELECT Id FROM dbo.AdAccount WHERE OrganizationId = @OrganizationId2",
                    ct: TestContext.Current.CancellationToken));
        }
    }
}
