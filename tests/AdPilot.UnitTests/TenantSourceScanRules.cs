using System.Text.RegularExpressions;

namespace AdPilot.UnitTests;

/// <summary>
/// T3 source scans (design.md §8): grep-level guards that tenant identity
/// cannot come from client input, IgnoreQueryFilters cannot appear in
/// production, raw SQL/Dapper stays inside TenantScopedSql + the named
/// allow-list, and org_id claim reads stay in tenant middleware + token
/// minting. Each rule takes (path, content) pairs so synthetic violations
/// prove the scan can fail. Limits stated in design §9: these catch the
/// obvious bypass; RLS + review catch the rest.
/// </summary>
public static partial class TenantSourceScanRules
{
    /// <summary>Files allowed to contain raw SQL / SqlCommand / Dapper calls.</summary>
    public static readonly string[] RawSqlAllowList =
    [
        "MembershipBootstrapQueries.cs", // T2 ADR-009 bootstrap (design §5)
        "SqlServerHealthCheck.cs",       // SELECT 1 readiness probe
        "TenantRlsSql.cs",               // migration RLS SQL generation
        "TenantScopedSql.cs",            // the helper itself (design §6)
        "SessionContextSetter.cs",       // sp_set_session_context (design §5)
    ];

    /// <summary>Files allowed to read/mint the org_id claim.</summary>
    public static readonly string[] OrgIdClaimAllowList =
    [
        "TenantMiddleware.cs",  // claims -> ambient tenant scope
        "JwtTokenService.cs",   // token minting
        "ReportTokenService.cs", // T12 report-token mint/validate
        "ReportTokenAuthMiddleware.cs", // T12 claims -> principal
    ];

    public static IReadOnlyList<string> ScanIgnoreQueryFilters(
        IEnumerable<(string Path, string Content)> files) =>
        files
            .Where(f => f.Content.Contains("IgnoreQueryFilters", StringComparison.Ordinal))
            .Select(f => $"{f.Path}: production IgnoreQueryFilters is forbidden (allow-list is empty)")
            .ToList();

    public static IReadOnlyList<string> ScanRawSql(
        IEnumerable<(string Path, string Content)> files)
    {
        var violations = new List<string>();
        foreach (var (path, content) in files)
        {
            if (RawSqlAllowList.Contains(Path.GetFileName(path)))
            {
                continue;
            }

            foreach (var pattern in RawSqlPatterns())
            {
                if (pattern.IsMatch(content))
                {
                    violations.Add(
                        $"{path}: raw SQL/Dapper pattern '{pattern}' outside " +
                        "TenantScopedSql and the allow-list");
                }
            }
        }

        return violations;
    }

    public static IReadOnlyList<string> ScanTenantFromClient(
        IEnumerable<(string Path, string Content)> files)
    {
        var violations = new List<string>();
        foreach (var (path, content) in files)
        {
            // Request DTO segments: split on type declarations, check each
            // *Request segment for a tenant property/parameter. Response
            // DTOs legitimately return organizationId and are exempt.
            var declarations = TypeDeclarationRegex().Matches(content);
            for (var i = 0; i < declarations.Count; i++)
            {
                var name = declarations[i].Groups[1].Value;
                if (!name.EndsWith("Request", StringComparison.Ordinal))
                {
                    continue;
                }

                // T4 design §4: SwitchOrganizationRequest is the SINGLE
                // allow-listed tenant-id-bearing DTO; its organization id
                // is a request re-validated against membership, never
                // trusted context. Any other tenant DTO still fails.
                if (name == "SwitchOrganizationRequest")
                {
                    continue;
                }

                var start = declarations[i].Index;
                var end = i + 1 < declarations.Count
                    ? declarations[i + 1].Index
                    : content.Length;
                var segment = content[start..end];
                if (TenantFieldRegex().IsMatch(segment))
                {
                    violations.Add(
                        $"{path}: request DTO {name} declares a tenant field; " +
                        "tenant identity comes only from verified claims");
                }
            }

            if (TenantBindingRegex().IsMatch(content))
            {
                violations.Add(
                    $"{path}: controller binds a tenant id from query/header");
            }
        }

        return violations;
    }

    /// <summary>
    /// Raw SQL aliases that are T-SQL reserved words must be bracket
    /// quoted: AS RowCount is a syntax error on SQL Server (CI
    /// 51212262628) that SQLite substitutes never catch.
    /// </summary>
    public static IReadOnlyList<string> ScanReservedSqlAliases(
        IEnumerable<(string Path, string Content)> files)
    {
        var violations = new List<string>();
        foreach (var (path, content) in files)
        {
            if (path.Contains("Migrations", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match match in ReservedAliasRegex().Matches(content))
            {
                violations.Add(
                    $"{path}: unquoted reserved SQL alias " +
                    $"'{match.Groups[1].Value}'; bracket-quote it");
            }
        }

        return violations;
    }

    public static IReadOnlyList<string> ScanOrgIdClaimReads(
        IEnumerable<(string Path, string Content)> files) =>
        files
            .Where(f => f.Content.Contains("\"org_id\"", StringComparison.Ordinal)
                        && !OrgIdClaimAllowList.Contains(Path.GetFileName(f.Path)))
            .Select(f => $"{f.Path}: org_id claim read outside tenant middleware / token minting")
            .ToList();

    /// <summary>All production .cs files under src/, excluding build output.</summary>
    public static IReadOnlyList<(string Path, string Content)> ReadProductionSources(
        string repoRoot) =>
        Directory.EnumerateFiles(
                Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(p => (Path.GetRelativePath(repoRoot, p), File.ReadAllText(p)))
            .ToList();

    private static Regex[] RawSqlPatterns() =>
    [
        FromSqlRegex(),
        ExecuteSqlRegex(),
        SqlQueryRawRegex(),
        NewSqlCommandRegex(),
        DapperCallRegex(),
        SqlMapperRegex(),
    ];

    [GeneratedRegex(
        @"\bAS\s+(RowCount|User|Order|Group|Key|Index|Table|Column|Check|Primary|Foreign|References|Values|Select|From|Where|Percent|Plan)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ReservedAliasRegex();

    [GeneratedRegex(@"\bFromSql\w*\s*\(")]
    private static partial Regex FromSqlRegex();

    [GeneratedRegex(@"\bExecuteSql\w*\s*\(")]
    private static partial Regex ExecuteSqlRegex();

    [GeneratedRegex(@"\bSqlQueryRaw\s*<")]
    private static partial Regex SqlQueryRawRegex();

    [GeneratedRegex(@"\bnew\s+SqlCommand\s*\(")]
    private static partial Regex NewSqlCommandRegex();

    // Dapper entry points are extension methods on IDbConnection, so the
    // receiver name is part of the pattern — otherwise every use-case
    // .ExecuteAsync( in the Api would false-positive. Grep-level limit
    // (design §9): a differently-named connection variable evades this;
    // SqlMapper and raw-SQL patterns above still apply.
    [GeneratedRegex(@"\b(connection|conn|dbConnection|sqlConnection)\s*\.\s*(Query|QueryAsync|QuerySingle|QuerySingleAsync|QueryFirst|QueryFirstAsync|Execute|ExecuteAsync|ExecuteScalar|ExecuteScalarAsync)\s*(<|\()",
        RegexOptions.IgnoreCase)]
    private static partial Regex DapperCallRegex();

    [GeneratedRegex(@"\bSqlMapper\b")]
    private static partial Regex SqlMapperRegex();

    [GeneratedRegex(@"\b(?:record|class)\s+(\w+)")]
    private static partial Regex TypeDeclarationRegex();

    [GeneratedRegex(@"\b(OrganizationId|TenantId)\b")]
    private static partial Regex TenantFieldRegex();

    [GeneratedRegex(@"\[(FromQuery|FromHeader)[^\]]*\]\s*[\w<>\?]+\s+(organizationId|tenantId)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex TenantBindingRegex();

    /// <summary>
    /// Authenticated-only actions with no permission policy, by name
    /// (T4 design §2): switch/accept may be called with a no-org token,
    /// authorization is the in-use-case check; logout/create-org/me are
    /// T2 authenticated endpoints. Everything else must declare a
    /// permission policy or AllowAnonymous.
    /// </summary>
    public static readonly string[] AuthenticatedOnlyAllowList =
    [
        "AuthController.SwitchOrganization",
        "AuthController.Logout",
        "OrganizationsController.Create",
        "MeController.Get",
        "InvitationAcceptController.Accept",
    ];

    /// <summary>Files allowed to construct/query the AuditLog entity.</summary>
    public static readonly string[] AuditLogAllowList =
    [
        "EfAuditWriter.cs",              // the single write door
        "EfMembershipAccessStore.cs",    // audit read query
        "EntityConfigurations.cs",       // EF mapping
        "AdPilotDbContext.cs",           // DbSet declaration
    ];

    /// <summary>
    /// Every controller action must carry a permission policy, be
    /// AllowAnonymous, or be a named authenticated-only allow-list entry
    /// — a new endpoint cannot silently ship ungated (FR-1.5).
    /// Grep-level: attributes are read from the text preceding each
    /// action method and its class declaration.
    /// </summary>
    public static IReadOnlyList<string> ScanUngatedEndpoints(
        IEnumerable<(string Path, string Content)> files)
    {
        var violations = new List<string>();
        foreach (var (path, content) in files)
        {
            if (!path.Contains("Controller", StringComparison.Ordinal))
            {
                continue;
            }

            var classMatches = ControllerClassRegex().Matches(content);
            for (var c = 0; c < classMatches.Count; c++)
            {
                var className = classMatches[c].Groups[1].Value;
                var classStart = classMatches[c].Index;
                var classEnd = c + 1 < classMatches.Count
                    ? classMatches[c + 1].Index
                    : content.Length;
                // Class attributes sit immediately before the declaration.
                var classAttrs = content[Math.Max(0, classStart - 400)..classStart];
                var classHasPolicy = classAttrs.Contains(
                    "Authorize(Policy", StringComparison.Ordinal);
                var segment = content[classStart..classEnd];

                foreach (Match action in ControllerActionRegex().Matches(segment))
                {
                    var methodName = action.Groups[2].Value;
                    var attrs = action.Groups[1].Value;
                    var gated =
                        classHasPolicy
                        || attrs.Contains("Authorize(Policy", StringComparison.Ordinal)
                        || attrs.Contains("AllowAnonymous", StringComparison.Ordinal)
                        || AuthenticatedOnlyAllowList.Contains(
                            $"{className}.{methodName}");
                    if (!gated)
                    {
                        violations.Add(
                            $"{path}: {className}.{methodName} has neither a " +
                            "permission policy, AllowAnonymous, nor an " +
                            "authenticated-only allow-list entry");
                    }
                }
            }
        }

        return violations;
    }

    /// <summary>
    /// Controllers declare permissions, never roles (FR-1.5): no role
    /// comparisons, Roles= attributes or IsInRole in the Api project.
    /// Role-ceiling rules live in use cases.
    /// </summary>
    public static IReadOnlyList<string> ScanControllerRoleChecks(
        IEnumerable<(string Path, string Content)> files)
    {
        var violations = new List<string>();
        foreach (var (path, content) in files)
        {
            if (!path.Contains("AdPilot.Api", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var pattern in RoleCheckPatterns())
            {
                if (pattern.IsMatch(content))
                {
                    violations.Add(
                        $"{path}: role check pattern '{pattern}' in Api; " +
                        "controllers declare permission policies only");
                }
            }
        }

        return violations;
    }

    /// <summary>
    /// AuditLog entity construction/querying only through the audit
    /// writer, the audit read store, EF configuration and the DbSet
    /// (design §6). Bootstrap accept writes audit via IAuditWriter
    /// staging / raw SQL inside its transaction, never the entity.
    /// </summary>
    public static IReadOnlyList<string> ScanAuditLogReferences(
        IEnumerable<(string Path, string Content)> files)
    {
        var violations = new List<string>();
        foreach (var (path, content) in files)
        {
            if (AuditLogAllowList.Contains(Path.GetFileName(path))
                || path.Contains("Migrations", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var pattern in AuditLogPatterns())
            {
                if (pattern.IsMatch(content))
                {
                    violations.Add(
                        $"{path}: AuditLog entity pattern '{pattern}' outside " +
                        "the audit writer / read store / EF configuration");
                }
            }
        }

        return violations;
    }

    private static Regex[] RoleCheckPatterns() =>
    [
        RolesAttributeRegex(),
        IsInRoleRegex(),
        RoleComparisonRegex(),
        RoleEnumLiteralRegex(),
    ];

    private static Regex[] AuditLogPatterns() =>
    [
        NewAuditLogRegex(),
        AuditLogsSetRegex(),
        AuditLogGenericRegex(),
    ];

    [GeneratedRegex(@"class\s+(\w+Controller)\b")]
    private static partial Regex ControllerClassRegex();

    // Attribute block (including the Http* attribute) + action signature.
    [GeneratedRegex(
        @"((?:\s*\[[^\]]+\])+)\s*public\s+(?:async\s+)?Task<IActionResult>\s+(\w+)\s*\(")]
    private static partial Regex ControllerActionRegex();

    [GeneratedRegex(@"\bRoles\s*=")]
    private static partial Regex RolesAttributeRegex();

    [GeneratedRegex(@"\bIsInRole\s*\(")]
    private static partial Regex IsInRoleRegex();

    [GeneratedRegex(@"\.Role\s*(==|!=)")]
    private static partial Regex RoleComparisonRegex();

    [GeneratedRegex(@"\bRole\.(Owner|Admin|Analyst|Viewer)\b")]
    private static partial Regex RoleEnumLiteralRegex();

    [GeneratedRegex(@"\bnew\s+AuditLog\b")]
    private static partial Regex NewAuditLogRegex();

    [GeneratedRegex(@"\.AuditLogs\b")]
    private static partial Regex AuditLogsSetRegex();

    [GeneratedRegex(@"\b(?:Set|Entity)<AuditLog>")]
    private static partial Regex AuditLogGenericRegex();
}
