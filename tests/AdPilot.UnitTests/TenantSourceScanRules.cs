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
}
