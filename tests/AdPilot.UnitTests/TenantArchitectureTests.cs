using Xunit;

namespace AdPilot.UnitTests;

/// <summary>
/// T3 guards (design.md §8, tasks 1.1): production source scans plus
/// synthetic-violation proofs that each scan can actually fail.
/// </summary>
public sealed class TenantArchitectureTests
{
    private static IReadOnlyList<(string Path, string Content)> Production =>
        TenantSourceScanRules.ReadProductionSources(ArchitectureRules.FindRepoRoot());

    [Fact]
    public void Production_has_no_IgnoreQueryFilters()
    {
        Assert.NotEmpty(Production);
        Assert.Empty(TenantSourceScanRules.ScanIgnoreQueryFilters(Production));
    }

    [Fact]
    public void Production_raw_sql_only_in_allow_list()
    {
        Assert.Empty(TenantSourceScanRules.ScanRawSql(Production));
    }

    [Fact]
    public void Production_accepts_no_tenant_from_client()
    {
        Assert.Empty(TenantSourceScanRules.ScanTenantFromClient(Production));
    }

    [Fact]
    public void Production_no_unquoted_reserved_sql_aliases()
    {
        Assert.Empty(
            TenantSourceScanRules.ScanReservedSqlAliases(Production));
    }

    [Theory]
    [InlineData("SELECT COUNT(Id) AS RowCount FROM Metric")]
    [InlineData("SELECT Id AS User FROM AppUser")]
    public void Synthetic_reserved_sql_alias_is_reported(string sql)
    {
        var files = new[] { ("src/X.cs", sql) };
        Assert.Single(
            TenantSourceScanRules.ScanReservedSqlAliases(files));
    }

    [Fact]
    public void Bracket_quoted_reserved_sql_alias_is_not_reported()
    {
        var files = new[]
        {
            ("src/X.cs", "SELECT COUNT(Id) AS [RowCount] FROM Metric"),
        };
        Assert.Empty(TenantSourceScanRules.ScanReservedSqlAliases(files));
    }

    [Fact]
    public void Production_org_id_claim_reads_confined()
    {
        Assert.Empty(TenantSourceScanRules.ScanOrgIdClaimReads(Production));
    }

    [Fact]
    public void Synthetic_IgnoreQueryFilters_is_reported()
    {
        var files = new[] { ("src/X.cs", "db.AdAccounts.IgnoreQueryFilters().ToList();") };
        Assert.Single(TenantSourceScanRules.ScanIgnoreQueryFilters(files));
    }

    [Theory]
    [InlineData("db.AdAccounts.FromSqlRaw(sql);")]
    [InlineData("db.Database.ExecuteSqlRaw(sql);")]
    [InlineData("var c = new SqlCommand(sql, conn);")]
    [InlineData("await conn.QueryAsync<Account>(sql);")]
    [InlineData("await SqlMapper.QueryAsync(conn, sql);")]
    public void Synthetic_raw_sql_is_reported(string code)
    {
        var files = new[] { ("src/AdPilot.Infrastructure/Evil.cs", code) };
        Assert.NotEmpty(TenantSourceScanRules.ScanRawSql(files));
    }

    [Fact]
    public void Allow_listed_raw_sql_is_not_reported()
    {
        var files = new[]
        {
            ("src/AdPilot.Infrastructure/Persistence/TenantScopedSql.cs",
                "await conn.QueryAsync<T>(sql);"),
            ("src/AdPilot.Infrastructure/Identity/MembershipBootstrapQueries.cs",
                "var c = new SqlCommand(sql, conn);"),
        };
        Assert.Empty(TenantSourceScanRules.ScanRawSql(files));
    }

    [Theory]
    [InlineData("public sealed record EvilRequest(Guid OrganizationId, string Name);")]
    [InlineData("public sealed class EvilRequest { public Guid TenantId { get; set; } }")]
    [InlineData("public IActionResult Get([FromQuery] Guid organizationId) => Ok();")]
    [InlineData("public IActionResult Get([FromHeader] string tenantId) => Ok();")]
    public void Synthetic_tenant_from_client_is_reported(string code)
    {
        var files = new[] { ("src/AdPilot.Application/Evil.cs", code) };
        Assert.NotEmpty(TenantSourceScanRules.ScanTenantFromClient(files));
    }

    [Fact]
    public void Response_dto_returning_organization_id_is_not_reported()
    {
        var files = new[]
        {
            ("src/AdPilot.Application/Dtos.cs",
                "public sealed record CreateRequest(string Name);\n" +
                "public sealed record MembershipDto(Guid OrganizationId, string Name);"),
        };
        Assert.Empty(TenantSourceScanRules.ScanTenantFromClient(files));
    }

    [Fact]
    public void Synthetic_org_id_claim_read_is_reported()
    {
        var files = new[] { ("src/AdPilot.Api/Evil.cs", "user.FindFirstValue(\"org_id\");") };
        Assert.Single(TenantSourceScanRules.ScanOrgIdClaimReads(files));
    }
}
