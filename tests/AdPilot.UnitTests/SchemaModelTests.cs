using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace AdPilot.UnitTests;

/// <summary>
/// T1 schema/RLS model tests (NFR-1, FR-3.3). These run offline against EF
/// model metadata — they prove the model and generated RLS SQL are shaped
/// correctly, not that SQL Server enforces them (that is the Testcontainers
/// suite in IntegrationTests, which needs Docker/CI).
/// </summary>
public sealed class SchemaModelTests
{
    private static readonly string[] ExpectedTenantTables =
    [
        "AdAccount", "Anomaly", "AuditLog", "BudgetChannelLimit", "BudgetPlan",
        "BudgetSimulationScenario",
        "Campaign", "DailyCampaignMetric", "Invitation", "RawIngestion",
        "Recommendation", "Report", "ReportToolCall", "SyncRun",
    ];

    private static IModel BuildModel()
    {
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer("Server=localhost;Database=AdPilotModelOnly;")
            .Options;
        using var context = new AdPilotDbContext(options);
        // Design-time model: check constraints are not in the runtime model.
        return context.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Model_has_all_17_data_model_tables_plus_t4_token_index()
    {
        var tables = BuildModel().GetEntityTypes()
            .Select(e => e.GetTableName())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            new[]
            {
                "AdAccount", "Anomaly", "AppUser", "AuditLog", "BudgetChannelLimit",
                "BudgetPlan", "BudgetSimulationScenario", "Campaign",
                "DailyCampaignMetric", "Invitation",
                "InvitationTokenIndex", "Membership", "Organization", "RawIngestion",
                "Recommendation",
                "RefreshToken", "Report", "ReportToolCall", "SyncRun",
            },
            tables);
    }

    [Fact]
    public void Tenant_tables_are_discovered_from_itenantowned_entities()
    {
        Assert.Equal(ExpectedTenantTables, TenantRlsSql.TenantTables(BuildModel()));
    }

    [Fact]
    public void Protected_tables_are_14_org_only_plus_membership_dual()
    {
        // ADR-009: Membership is RLS-protected with a dual predicate, so
        // discovery yields 14 org-only tables + 1 bridge table = 15
        // (T16 adds BudgetSimulationScenario).
        var tables = TenantRlsSql.RlsTables(BuildModel());
        Assert.Equal(ExpectedTenantTables, tables.TenantTables);
        Assert.Equal(new[] { "Membership" }, tables.BridgeTables);
        Assert.Equal(15, tables.ProtectedCount);
    }

    [Fact]
    public void Identity_tables_are_not_tenant_owned()
    {
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(Organization)));
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(AppUser)));
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(RefreshToken)));
        // T4 design §7: token-hash lookup index is non-tenant (hashes only).
        Assert.False(
            typeof(ITenantOwned).IsAssignableFrom(typeof(InvitationTokenIndex)));
        // Membership is the bridge case: tenant-owned, but dual-predicate.
        Assert.True(typeof(IBridgeTenantOwned).IsAssignableFrom(typeof(Membership)));
        Assert.True(typeof(ITenantOwned).IsAssignableFrom(typeof(Membership)));
    }

    [Fact]
    public void Policy_sql_has_filter_and_both_block_predicates_per_tenant_table()
    {
        var sql = TenantRlsSql.CreatePolicySql(
            new RlsTableSet(ExpectedTenantTables, ["Membership"]));
        foreach (var table in ExpectedTenantTables)
        {
            Assert.Contains(
                $"ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}]",
                sql);
            Assert.Contains(
                $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER INSERT",
                sql);
            Assert.Contains(
                $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER UPDATE",
                sql);
        }

        Assert.Contains("WITH (STATE = ON)", sql);
        // 15 protected tables x (1 FILTER + 2 BLOCK).
        Assert.Equal(15, CountOccurrences(sql, "ADD FILTER PREDICATE"));
        Assert.Equal(30, CountOccurrences(sql, "ADD BLOCK PREDICATE"));
    }

    [Fact]
    public void Membership_filter_is_dual_but_blocks_are_org_only()
    {
        var sql = TenantRlsSql.CreatePolicySql(
            new RlsTableSet(ExpectedTenantTables, ["Membership"]));
        // Reads: org context OR user context (login bootstrap, ADR-009).
        Assert.Contains(
            "ADD FILTER PREDICATE Security.fn_MembershipPredicate(OrganizationId, UserId) " +
            "ON dbo.[Membership]",
            sql);
        // Writes: org context only — user context alone never writes.
        Assert.Contains(
            "ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) " +
            "ON dbo.[Membership] AFTER INSERT",
            sql);
        Assert.Contains(
            "ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) " +
            "ON dbo.[Membership] AFTER UPDATE",
            sql);
        // The dual function must never guard a write, on any table.
        Assert.DoesNotContain(
            "ADD BLOCK PREDICATE Security.fn_MembershipPredicate", sql);
        Assert.Equal(1, CountOccurrences(sql, "fn_MembershipPredicate"));
    }

    [Fact]
    public void Membership_predicate_function_is_dual_and_null_safe()
    {
        var sql = TenantRlsSql.CreateMembershipPredicateFunctionSql;
        Assert.Contains("WITH SCHEMABINDING", sql);
        Assert.Contains(
            "@OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') " +
            "AS uniqueidentifier)",
            sql);
        Assert.Contains(
            "@UserId = TRY_CAST(SESSION_CONTEXT(N'UserId') AS uniqueidentifier)",
            sql);
        Assert.Contains(" OR ", sql);
    }

    [Fact]
    public void Policy_sql_refuses_an_empty_protected_table_list()
    {
        Assert.Throws<ArgumentException>(
            () => TenantRlsSql.CreatePolicySql(new RlsTableSet([], [])));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    [Fact]
    public void Every_tenant_entity_has_a_parent_key_containing_organization()
    {
        foreach (var entity in BuildModel().GetEntityTypes()
                     .Where(e => typeof(ITenantOwned).IsAssignableFrom(e.ClrType)))
        {
            var keys = entity.GetKeys().Select(k => k.Properties.Select(p => p.Name).ToArray());
            Assert.True(
                keys.Any(props => props.Contains(nameof(ITenantOwned.OrganizationId))),
                $"{entity.ClrType.Name} has no key containing OrganizationId.");
            var organizationId = entity.FindProperty(nameof(ITenantOwned.OrganizationId));
            Assert.NotNull(organizationId);
            Assert.False(organizationId.IsNullable);
        }
    }

    [Fact]
    public void Foreign_keys_between_tenant_tables_are_composite_with_organization()
    {
        foreach (var entity in BuildModel().GetEntityTypes()
                     .Where(e => typeof(ITenantOwned).IsAssignableFrom(e.ClrType)))
        {
            foreach (var fk in entity.GetForeignKeys()
                         .Where(fk => typeof(ITenantOwned)
                             .IsAssignableFrom(fk.PrincipalEntityType.ClrType)))
            {
                Assert.Equal(
                    nameof(ITenantOwned.OrganizationId),
                    fk.Properties[0].Name);
                Assert.True(
                    fk.Properties.Count >= 2,
                    $"{entity.ClrType.Name} -> {fk.PrincipalEntityType.ClrType.Name} " +
                    "foreign key is not composite.");
            }
        }
    }

    [Fact]
    public void Named_indexes_from_the_data_model_exist_with_right_uniqueness()
    {
        var indexes = BuildModel().GetEntityTypes()
            .SelectMany(e => e.GetIndexes())
            .ToDictionary(i => i.GetDatabaseName()!, i => i);
        foreach (var unique in new[]
                 {
                     "UX_Metric_Natural", "UX_Campaign_External",
                     "UX_AdAccount_External", "UX_Membership", "UX_Anomaly_Dedupe",
                 })
        {
            Assert.True(indexes.TryGetValue(unique, out var index), $"Missing {unique}");
            Assert.True(index.IsUnique, $"{unique} must be unique");
        }

        foreach (var plain in new[]
                 {
                     "IX_Metric_Org_Date", "IX_Anomaly_Org_Status",
                     "IX_Report_Org_Created",
                 })
        {
            Assert.True(indexes.ContainsKey(plain), $"Missing {plain}");
        }
    }

    [Fact]
    public void Enum_properties_are_stored_as_strings_with_check_constraints()
    {
        var model = BuildModel();
        var enumProperties = model.GetEntityTypes()
            .SelectMany(e => e.GetProperties()
                .Where(p => p.ClrType.IsEnum)
                .Select(p => (Entity: e, Property: p)))
            .ToArray();
        Assert.NotEmpty(enumProperties);
        foreach (var (entity, property) in enumProperties)
        {
            Assert.Equal(typeof(string), property.GetProviderClrType());
            var constraintName = $"CK_{entity.GetTableName()}_{property.Name}";
            Assert.Contains(
                entity.GetCheckConstraints(),
                c => c.Name == constraintName);
        }
    }

    [Fact]
    public void Metric_table_has_identity_key_and_measure_check_constraints()
    {
        var metric = BuildModel().FindEntityType(typeof(DailyCampaignMetric));
        Assert.NotNull(metric);
        var id = metric.FindProperty(nameof(DailyCampaignMetric.Id));
        Assert.NotNull(id);
        Assert.Equal(ValueGenerated.OnAdd, id.ValueGenerated);
        var checks = metric.GetCheckConstraints().Select(c => c.Name).ToArray();
        Assert.Contains("CK_Metric_ClicksLeImpressions", checks);
        Assert.Contains("CK_Metric_Spend", checks);
        Assert.Contains("CK_Metric_Impressions", checks);
        Assert.Contains("CK_Metric_Clicks", checks);
        Assert.Contains("CK_Metric_Conversions", checks);
        Assert.Contains("CK_Metric_ConversionValue", checks);
    }
}
