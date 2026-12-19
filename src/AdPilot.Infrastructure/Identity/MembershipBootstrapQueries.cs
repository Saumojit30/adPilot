using AdPilot.Application.Identity;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Identity;

/// <summary>
/// The two ADR-009 bootstrap paths (design.md §5), narrow and named.
/// T3 replaces these internals with ITenantContext + the session-context
/// connection interceptor; callers do not change.
///
/// SQL Server path: dedicated connection, session context set read-only
/// before querying/writing, disposed after — no pooled-connection
/// leakage, no competing tenant machinery.
///
/// Non-SQL-Server providers (SQLite in local API tests) have no RLS or
/// session context: the same queries run through EF so endpoint/token
/// logic is exercised, but that proves NOTHING about RLS or bootstrap
/// predicate behaviour. Real verification is the CI Testcontainers
/// suite (design.md §6).
/// </summary>
public sealed class MembershipBootstrapQueries(AdPilotDbContext db) : IMembershipBootstrap
{
    private bool IsSqlServer =>
        db.Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true;

    public async Task<IReadOnlyList<MembershipInfo>> GetMembershipsForUserAsync(
        Guid userId, CancellationToken ct)
    {
        if (!IsSqlServer)
        {
            return await db.Memberships.AsNoTracking()
                .Where(m => m.UserId == userId)
                .Join(
                    db.Organizations.AsNoTracking(),
                    m => m.OrganizationId,
                    o => o.Id,
                    (m, o) => new MembershipInfo(m.OrganizationId, o.Name, m.Role, o.CreatedUtc))
                .ToListAsync(ct);
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        // UserId context only: dual FILTER predicate returns exactly
        // this user's memberships (ADR-009). Set after password
        // verification by the caller.
        await SetSessionContextAsync(connection, "UserId", userId, ct);
        await using var command = new SqlCommand(
            "SELECT m.OrganizationId, o.Name, m.Role, o.CreatedUtc " +
            "FROM dbo.Membership AS m " +
            "JOIN dbo.Organization AS o ON o.Id = m.OrganizationId " +
            "WHERE m.UserId = @userId",
            connection);
        command.Parameters.AddWithValue("@userId", userId);
        var results = new List<MembershipInfo>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new MembershipInfo(
                reader.GetGuid(0),
                reader.GetString(1),
                Enum.Parse<Role>(reader.GetString(2)),
                reader.GetDateTime(3)));
        }

        return results;
    }

    public async Task CreateOrganizationWithOwnerAsync(
        Organization organization, Guid ownerUserId, CancellationToken ct)
    {
        if (!IsSqlServer)
        {
            db.Organizations.Add(organization);
            db.Memberships.Add(new Membership
            {
                UserId = ownerUserId,
                OrganizationId = organization.Id,
                Role = Role.Owner,
            });
            await db.SaveChangesAsync(ct);
            return;
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        // OrganizationId context set server-side to the app-generated
        // GUID before the membership write, satisfying the org-only
        // BLOCK predicate (ADR-009 bootstrap rule).
        await SetSessionContextAsync(connection, "OrganizationId", organization.Id, ct);
        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            await using (var insertOrg = new SqlCommand(
                "INSERT INTO dbo.Organization " +
                "(Id, Name, ReportingCurrency, Sensitivity, CreatedUtc) " +
                "VALUES (@id, @name, @currency, @sensitivity, @createdUtc)",
                connection, transaction))
            {
                insertOrg.Parameters.AddWithValue("@id", organization.Id);
                insertOrg.Parameters.AddWithValue("@name", organization.Name);
                insertOrg.Parameters.AddWithValue("@currency", organization.ReportingCurrency);
                insertOrg.Parameters.AddWithValue(
                    "@sensitivity", organization.Sensitivity.ToString());
                insertOrg.Parameters.AddWithValue("@createdUtc", organization.CreatedUtc);
                await insertOrg.ExecuteNonQueryAsync(ct);
            }

            await using (var insertMembership = new SqlCommand(
                "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
                "VALUES (@userId, @organizationId, @role)",
                connection, transaction))
            {
                insertMembership.Parameters.AddWithValue("@userId", ownerUserId);
                insertMembership.Parameters.AddWithValue("@organizationId", organization.Id);
                insertMembership.Parameters.AddWithValue("@role", Role.Owner.ToString());
                await insertMembership.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    private static async Task SetSessionContextAsync(
        SqlConnection connection, string key, Guid value, CancellationToken ct)
    {
        await using var command = new SqlCommand(
            "EXEC sp_set_session_context @key = @key, @value = @value, @read_only = 1;",
            connection);
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@value", value);
        await command.ExecuteNonQueryAsync(ct);
    }
}
