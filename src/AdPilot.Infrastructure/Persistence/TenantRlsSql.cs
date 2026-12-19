using AdPilot.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// Generates the row-level-security SQL from the EF model (data-model.md
/// "Row-level security", NFR-1, ADR-002). The tenant table list comes from
/// <see cref="ITenantOwned"/> entity types in the model — never a hand-kept
/// list — so adding a tenant entity automatically adds its predicates in
/// the next migration that calls this.
/// </summary>
public static class TenantRlsSql
{
    /// <summary>Tenant table names (schema-qualified as dbo) from the model, sorted.</summary>
    public static IReadOnlyList<string> TenantTables(IModel model)
    {
        return model.GetEntityTypes()
            .Where(entity => typeof(ITenantOwned).IsAssignableFrom(entity.ClrType))
            .Select(entity => entity.GetTableName()
                ?? throw new InvalidOperationException(
                    $"{entity.ClrType.Name} is ITenantOwned but has no table mapping."))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Tenant tables from a freshly built model. Migrations call this so the
    /// policy always matches the current model; building the model needs no
    /// database connection.
    /// </summary>
    public static IReadOnlyList<string> TenantTablesFromModel()
    {
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer("Server=localhost;Database=AdPilotModelOnly;")
            .Options;
        using var context = new AdPilotDbContext(options);
        return TenantTables(context.Model);
    }

    // Each statement is returned separately because CREATE SCHEMA / CREATE
    // FUNCTION must be the first statement in their batch.

    public static string CreateSchemaSql =>
        "CREATE SCHEMA Security;";

    public static string CreatePredicateFunctionSql =>
        """
        CREATE FUNCTION Security.fn_TenantPredicate(@OrganizationId uniqueidentifier)
        RETURNS TABLE
        WITH SCHEMABINDING
        AS RETURN
            SELECT 1 AS Allowed
            WHERE @OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier);
        """;

    /// <summary>One policy: FILTER + BLOCK (insert, update) per tenant table.</summary>
    public static string CreatePolicySql(IReadOnlyList<string> tenantTables)
    {
        if (tenantTables.Count == 0)
        {
            throw new ArgumentException(
                "No tenant tables: refusing to create an empty security policy.",
                nameof(tenantTables));
        }

        var predicates = tenantTables.SelectMany(table => new[]
        {
            $"ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}]",
            $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER INSERT",
            $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER UPDATE",
        });
        return "CREATE SECURITY POLICY Security.TenantPolicy\n    "
            + string.Join(",\n    ", predicates)
            + "\n    WITH (STATE = ON);";
    }

    /// <summary>
    /// AuditLog is append-only for the app login (INSERT+SELECT). Applied
    /// conditionally because the adpilot_app user is created by
    /// deploy/sql/create-logins.sql, which may run before or after migrations.
    /// </summary>
    public static string AuditLogGrantSql =>
        """
        IF USER_ID(N'adpilot_app') IS NOT NULL
        BEGIN
            DENY UPDATE, DELETE ON dbo.AuditLog TO adpilot_app;
            GRANT SELECT ON Security.fn_TenantPredicate TO adpilot_app;
        END;
        """;

    public static string DropPolicySql =>
        "DROP SECURITY POLICY IF EXISTS Security.TenantPolicy;";

    public static string DropPredicateFunctionSql =>
        "DROP FUNCTION IF EXISTS Security.fn_TenantPredicate;";

    public static string DropSchemaSql =>
        "DROP SCHEMA IF EXISTS Security;";
}
