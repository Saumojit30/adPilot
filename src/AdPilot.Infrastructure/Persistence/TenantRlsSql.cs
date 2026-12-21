using AdPilot.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// The RLS-protected tables discovered from the EF model, split by
/// predicate shape: org-only tables (<see cref="ITenantOwned"/>) and
/// bridge tables (<see cref="IBridgeTenantOwned"/>, dual-predicate).
/// </summary>
public sealed record RlsTableSet(
    IReadOnlyList<string> TenantTables,
    IReadOnlyList<string> BridgeTables)
{
    /// <summary>Total protected tables (org-only + bridge).</summary>
    public int ProtectedCount => TenantTables.Count + BridgeTables.Count;
}

/// <summary>
/// Generates the row-level-security SQL from the EF model (data-model.md
/// "Row-level security", NFR-1, ADR-002, ADR-009). The protected table
/// lists come from <see cref="ITenantOwned"/> / <see cref="IBridgeTenantOwned"/>
/// entity types in the model — never a hand-kept list — so adding a tenant
/// entity automatically adds its predicates in the next migration that
/// calls this.
///
/// Predicate shapes:
/// - Org-only tables: FILTER + BLOCK(insert/update) all require
///   OrganizationId = session OrganizationId context.
/// - Bridge tables (Membership): FILTER allows OrganizationId = session
///   OrganizationId OR UserId = session UserId (login bootstrap sets only
///   the UserId context, after password verification, so a user sees
///   exactly their own memberships). BLOCK(insert/update) stays org-only:
///   user context alone must never permit a write, or a user could insert
///   themselves into another organization as Owner. Bootstrap writes
///   (org creation with an app-generated GUID, invitation accept after
///   token validation) must set the OrganizationId session context
///   server-side before writing (T2/T3 responsibility).
/// - With neither context set, TRY_CAST yields NULL, equality never
///   matches, and every protected table returns zero rows / blocks writes.
/// </summary>
public static class TenantRlsSql
{
    /// <summary>Org-only tenant table names from the model, sorted.</summary>
    public static IReadOnlyList<string> TenantTables(IModel model) =>
        TablesWhere(model, entity =>
            typeof(ITenantOwned).IsAssignableFrom(entity.ClrType)
            && !typeof(IBridgeTenantOwned).IsAssignableFrom(entity.ClrType));

    /// <summary>Bridge (dual-predicate) table names from the model, sorted.</summary>
    public static IReadOnlyList<string> BridgeTables(IModel model) =>
        TablesWhere(model, entity =>
            typeof(IBridgeTenantOwned).IsAssignableFrom(entity.ClrType));

    /// <summary>All RLS-protected tables from the model, split by shape.</summary>
    public static RlsTableSet RlsTables(IModel model) =>
        new(TenantTables(model), BridgeTables(model));

    /// <summary>
    /// Protected tables from a freshly built model. Migrations call this so
    /// the policy always matches the current model; building the model
    /// needs no database connection.
    /// </summary>
    public static RlsTableSet RlsTablesFromModel()
    {
        var options = new DbContextOptionsBuilder<AdPilotDbContext>()
            .UseSqlServer("Server=localhost;Database=AdPilotModelOnly;")
            .Options;
        using var context = new AdPilotDbContext(options);
        return RlsTables(context.Model);
    }

    private static IReadOnlyList<string> TablesWhere(
        IModel model, Func<IEntityType, bool> predicate)
    {
        return model.GetEntityTypes()
            .Where(predicate)
            .Select(entity => entity.GetTableName()
                ?? throw new InvalidOperationException(
                    $"{entity.ClrType.Name} is tenant-owned but has no table mapping."))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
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

    /// <summary>
    /// Dual read predicate for bridge tables (Membership): visible when the
    /// row's organization matches the session OrganizationId context OR the
    /// row's user matches the session UserId context. NULL-safe: an unset
    /// context casts to NULL and equality never matches.
    /// </summary>
    public static string CreateMembershipPredicateFunctionSql =>
        """
        CREATE FUNCTION Security.fn_MembershipPredicate(
            @OrganizationId uniqueidentifier, @UserId uniqueidentifier)
        RETURNS TABLE
        WITH SCHEMABINDING
        AS RETURN
            SELECT 1 AS Allowed
            WHERE @OrganizationId = TRY_CAST(SESSION_CONTEXT(N'OrganizationId') AS uniqueidentifier)
               OR @UserId = TRY_CAST(SESSION_CONTEXT(N'UserId') AS uniqueidentifier);
        """;

    /// <summary>
    /// One policy over every protected table: FILTER + BLOCK (insert,
    /// update) each. Bridge tables get the dual FILTER but org-only BLOCKs.
    /// </summary>
    public static string CreatePolicySql(RlsTableSet tables)
    {
        if (tables.ProtectedCount == 0)
        {
            throw new ArgumentException(
                "No protected tables: refusing to create an empty security policy.",
                nameof(tables));
        }

        var predicates = tables.TenantTables.SelectMany(table => new[]
        {
            $"ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}]",
            $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER INSERT",
            $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER UPDATE",
        }).Concat(tables.BridgeTables.SelectMany(table => new[]
        {
            // Reads: org context OR user context (login bootstrap).
            $"ADD FILTER PREDICATE Security.fn_MembershipPredicate(OrganizationId, UserId) ON dbo.[{table}]",
            // Writes: org context only — user context alone never writes.
            $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER INSERT",
            $"ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER UPDATE",
        }));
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
            GRANT SELECT ON Security.fn_MembershipPredicate TO adpilot_app;
        END;
        """;

    /// <summary>
    /// ALTER POLICY adding FILTER + BLOCK predicates for one org-only
    /// tenant table created by a later migration (T16
    /// BudgetSimulationScenario): the table does not exist when
    /// InitialCreate creates the policy on a fresh database, and an
    /// existing database's policy does not gain predicates by itself.
    /// </summary>
    public static string AddTablePredicatesSql(string table) =>
        $"""
        ALTER SECURITY POLICY Security.TenantPolicy
            ADD FILTER PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}],
            ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER INSERT,
            ADD BLOCK PREDICATE Security.fn_TenantPredicate(OrganizationId) ON dbo.[{table}] AFTER UPDATE;
        """;

    /// <summary>Reverse of <see cref="AddTablePredicatesSql"/> for Down.</summary>
    public static string DropTablePredicatesSql(string table) =>
        $"""
        ALTER SECURITY POLICY Security.TenantPolicy
            DROP FILTER PREDICATE ON dbo.[{table}],
            DROP BLOCK PREDICATE ON dbo.[{table}] AFTER INSERT,
            DROP BLOCK PREDICATE ON dbo.[{table}] AFTER UPDATE;
        """;

    public static string DropPolicySql =>
        "DROP SECURITY POLICY IF EXISTS Security.TenantPolicy;";

    public static string DropPredicateFunctionsSql =>
        """
        DROP FUNCTION IF EXISTS Security.fn_MembershipPredicate;
        DROP FUNCTION IF EXISTS Security.fn_TenantPredicate;
        """;

    public static string DropSchemaSql =>
        "DROP SCHEMA IF EXISTS Security;";
}
