using System.Text.RegularExpressions;
using AdPilot.Application.Tenancy;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AdPilot.Infrastructure.Persistence;

/// <summary>
/// The only door for Dapper/raw SQL (ADR-004, T3 decision 2: built in
/// T3 before the first analytics query exists). Rules, all enforced
/// before execution:
/// - a tenant context is required (throws otherwise);
/// - the SQL must contain the @OrganizationId predicate token;
/// - callers may not supply their own OrganizationId parameter — the
///   helper injects it from context;
/// - execution runs over the DbContext connection, opened through EF
///   so the session-context interceptor applies and RLS backstops
///   even a predicate the token check let through (e.g. the token in
///   a comment — residual hole named in design §9).
/// No production caller in T3; unit tests pin the rules, one CI
/// integration test runs a real query.
/// </summary>
public sealed partial class TenantScopedSql(
    AdPilotDbContext db, ITenantContext tenant)
{
    public async Task<IReadOnlyList<T>> QueryAsync<T>(
        string sql, object? parameters = null, CancellationToken ct = default)
    {
        var organizationId = Validate(sql, parameters, tenant);
        var merged = MergeParameters(parameters, organizationId);

        await db.Database.OpenConnectionAsync(ct);
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        var rows = await connection.QueryAsync<T>(
            new CommandDefinition(sql, merged, transaction, cancellationToken: ct));
        return rows.AsList();
    }

    /// <summary>Validation rules, separated so unit tests pin them without a database.</summary>
    internal static Guid Validate(string sql, object? parameters, ITenantContext tenant)
    {
        if (string.IsNullOrWhiteSpace(sql)
            || !OrganizationIdTokenRegex().IsMatch(sql))
        {
            throw new ArgumentException(
                "Tenant-scoped SQL must contain the @OrganizationId predicate token.",
                nameof(sql));
        }

        if (CallerSuppliedOrganizationId(parameters))
        {
            throw new ArgumentException(
                "Callers must not supply an OrganizationId parameter; " +
                "TenantScopedSql injects it from the tenant context.",
                nameof(parameters));
        }

        return tenant.RequireOrganizationId();
    }

    private static bool CallerSuppliedOrganizationId(object? parameters) =>
        parameters switch
        {
            null => false,
            DynamicParameters dynamic => dynamic.ParameterNames.Any(
                name => string.Equals(
                    name.TrimStart('@'), "OrganizationId",
                    StringComparison.OrdinalIgnoreCase)),
            IDictionary<string, object?> dictionary => dictionary.Keys.Any(
                name => string.Equals(
                    name.TrimStart('@'), "OrganizationId",
                    StringComparison.OrdinalIgnoreCase)),
            _ => parameters.GetType().GetProperties().Any(
                property => string.Equals(
                    property.Name, "OrganizationId",
                    StringComparison.OrdinalIgnoreCase)),
        };

    private static DynamicParameters MergeParameters(
        object? parameters, Guid organizationId)
    {
        var merged = new DynamicParameters();
        switch (parameters)
        {
            case null:
                break;
            case DynamicParameters dynamic:
                merged.AddDynamicParams(dynamic);
                break;
            case IDictionary<string, object?> dictionary:
                foreach (var (name, value) in dictionary)
                {
                    merged.Add(name, value);
                }

                break;
            default:
                merged.AddDynamicParams(parameters);
                break;
        }

        merged.Add("OrganizationId", organizationId);
        return merged;
    }

    [GeneratedRegex(@"(?<![\w@])@OrganizationId(?![\w])", RegexOptions.IgnoreCase)]
    private static partial Regex OrganizationIdTokenRegex();
}
