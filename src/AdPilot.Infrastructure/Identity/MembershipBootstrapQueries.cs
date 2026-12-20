using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Infrastructure.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Identity;

/// <summary>
/// The ADR-009 bootstrap paths, narrow and named. T3 kept this helper
/// unchanged in behaviour; T4 adds exactly the invitation-accept pair
/// (design §7) and no generalisation. It shares SessionContextSetter
/// with the interceptor. T2 callers do not change.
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
public sealed class MembershipBootstrapQueries(
    AdPilotDbContext db,
    ITenantScope? tenantScope = null,
    IAuditWriter? auditWriter = null) : IMembershipBootstrap
{
    private IAuditWriter Audit =>
        auditWriter ?? new EfAuditWriter(db, TimeProvider.System);

    private bool IsSqlServer =>
        db.Database.ProviderName?.Contains("SqlServer", StringComparison.Ordinal) == true;

    public async Task<IReadOnlyList<MembershipInfo>> GetMembershipsForUserAsync(
        Guid userId, CancellationToken ct)
    {
        if (!IsSqlServer)
        {
            // SQLite substitute: the EF dual filter mirrors RLS, so the
            // read runs under a user-only scope exactly as the SQL
            // Server path sets UserId session context. Proves app-layer
            // semantics only, never RLS.
            using var scope = tenantScope?.BeginUser(userId);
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
        await SessionContextSetter.SetAsync(connection, null, userId, ct);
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
            // SQLite substitute: establish the org scope server-side
            // (app-generated GUID) so SaveChanges tenant rules see the
            // same shape the SQL Server BLOCK predicate enforces.
            using var scope = tenantScope?.BeginOrganization(
                organization.Id, ownerUserId, Role.Owner);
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
        await SessionContextSetter.SetAsync(connection, organization.Id, ownerUserId, ct);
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


    public async Task<InvitationAcceptInfo?> FindInvitationByTokenHashAsync(
        string tokenHash, CancellationToken ct)
    {
        if (!IsSqlServer)
        {
            // SQLite substitute: index is non-tenant; the invitation read
            // then runs under an org scope mirroring the SQL Server
            // server-set session context. App-layer semantics only.
            var index = await db.InvitationTokenIndexes.AsNoTracking()
                .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, ct);
            if (index is null)
            {
                return null;
            }

            using var scope = tenantScope?.BeginOrganization(index.OrganizationId);
            var invitation = await db.Invitations.AsNoTracking()
                .FirstOrDefaultAsync(
                    i => i.Id == index.InvitationId
                         && i.OrganizationId == index.OrganizationId, ct);
            return invitation is null ? null : ToAcceptInfo(invitation);
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        // Index first, with no tenant context: InvitationTokenIndex is
        // non-tenant (hashes only), while Invitation itself is org-only
        // RLS and invisible until the org is known (design §7).
        var resolved = await LookupIndexAsync(connection, null, tokenHash, ct);
        if (resolved is null)
        {
            return null;
        }

        await SessionContextSetter.SetAsync(
            connection, resolved.Value.OrganizationId, null, ct);
        await using var command = new SqlCommand(
            "SELECT Id, OrganizationId, Email, Role, ExpiresUtc, AcceptedUtc, RevokedUtc " +
            "FROM dbo.Invitation WHERE Id = @id AND OrganizationId = @organizationId",
            connection);
        command.Parameters.AddWithValue("@id", resolved.Value.InvitationId);
        command.Parameters.AddWithValue(
            "@organizationId", resolved.Value.OrganizationId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new InvitationAcceptInfo(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            Enum.Parse<Role>(reader.GetString(3)),
            reader.GetDateTime(4),
            reader.IsDBNull(5) ? null : reader.GetDateTime(5),
            reader.IsDBNull(6) ? null : reader.GetDateTime(6));
    }

    public async Task<AcceptInvitationOutcome> AcceptInvitationAsync(
        AcceptInvitationCommand command, CancellationToken ct)
    {
        return IsSqlServer
            ? await AcceptInvitationSqlServerAsync(command, ct)
            : await AcceptInvitationSubstituteAsync(command, ct);
    }

    private async Task<AcceptInvitationOutcome> AcceptInvitationSubstituteAsync(
        AcceptInvitationCommand command, CancellationToken ct)
    {
        // SQLite substitute for the SQL Server transaction below: same
        // validation order, org scope established server-side from the
        // index row before any Membership write. Proves app logic only.
        var index = await db.InvitationTokenIndexes.AsNoTracking()
            .FirstOrDefaultAsync(i => i.TokenHash == command.TokenHash, ct);
        if (index is null)
        {
            return AcceptInvitationOutcome.NotFound;
        }

        using var scope = tenantScope?.BeginOrganization(
            index.OrganizationId, command.CallerUserId);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var invitation = await db.Invitations.FirstOrDefaultAsync(
            i => i.Id == index.InvitationId
                 && i.OrganizationId == index.OrganizationId, ct);
        var outcome = ClassifyAccept(invitation, command);
        if (outcome == AcceptInvitationOutcome.EmailMismatch)
        {
            Audit.Stage(command.DeniedAudit);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return outcome;
        }

        if (outcome != AcceptInvitationOutcome.Accepted)
        {
            return outcome;
        }

        var alreadyMember = await db.Memberships.AnyAsync(
            m => m.OrganizationId == index.OrganizationId
                 && m.UserId == command.CallerUserId, ct);
        if (alreadyMember)
        {
            return AcceptInvitationOutcome.AlreadyMember;
        }

        db.Memberships.Add(new Membership
        {
            UserId = command.CallerUserId,
            OrganizationId = index.OrganizationId,
            Role = invitation!.Role,
        });
        invitation.AcceptedUtc = command.NowUtc;
        // Index row retained until expiry so token reuse resolves to
        // 409 already_accepted (spec) instead of indistinguishable 404;
        // it holds only the hash. Revoke/resend delete/replace it.
        Audit.Stage(command.AcceptedAudit);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return AcceptInvitationOutcome.Accepted;
    }

    private async Task<AcceptInvitationOutcome> AcceptInvitationSqlServerAsync(
        AcceptInvitationCommand command, CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        var resolved = await LookupIndexAsync(connection, null, command.TokenHash, ct);
        if (resolved is null)
        {
            return AcceptInvitationOutcome.NotFound;
        }

        var (invitationId, organizationId) = resolved.Value;
        // OrganizationId context set server-side, only after the token
        // hash resolved to this organization (ADR-009 ordering). The
        // org-only BLOCK predicate is the backstop for the insert below.
        await SessionContextSetter.SetAsync(
            connection, organizationId, command.CallerUserId, ct);
        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            InvitationAcceptInfo? info;
            await using (var select = new SqlCommand(
                "SELECT Id, OrganizationId, Email, Role, ExpiresUtc, AcceptedUtc, RevokedUtc " +
                "FROM dbo.Invitation WITH (UPDLOCK, ROWLOCK) " +
                "WHERE Id = @id AND OrganizationId = @organizationId",
                connection, transaction))
            {
                select.Parameters.AddWithValue("@id", invitationId);
                select.Parameters.AddWithValue("@organizationId", organizationId);
                await using var reader = await select.ExecuteReaderAsync(ct);
                info = await reader.ReadAsync(ct)
                    ? new InvitationAcceptInfo(
                        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                        Enum.Parse<Role>(reader.GetString(3)), reader.GetDateTime(4),
                        reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                        reader.IsDBNull(6) ? null : reader.GetDateTime(6))
                    : null;
            }

            var outcome = ClassifyAccept(info, command);
            if (outcome == AcceptInvitationOutcome.EmailMismatch)
            {
                await InsertAuditAsync(
                    connection, transaction, command.DeniedAudit, command.NowUtc, ct);
                await transaction.CommitAsync(ct);
                return outcome;
            }

            if (outcome != AcceptInvitationOutcome.Accepted || info is null)
            {
                await transaction.RollbackAsync(ct);
                return outcome;
            }

            await using (var memberCheck = new SqlCommand(
                "SELECT COUNT(*) FROM dbo.Membership " +
                "WHERE UserId = @userId AND OrganizationId = @organizationId",
                connection, transaction))
            {
                memberCheck.Parameters.AddWithValue("@userId", command.CallerUserId);
                memberCheck.Parameters.AddWithValue("@organizationId", organizationId);
                if (Convert.ToInt32(await memberCheck.ExecuteScalarAsync(ct)) > 0)
                {
                    await transaction.RollbackAsync(ct);
                    return AcceptInvitationOutcome.AlreadyMember;
                }
            }

            await ExecuteInTransactionAsync(connection, transaction,
                "INSERT INTO dbo.Membership (UserId, OrganizationId, Role) " +
                "VALUES (@userId, @organizationId, @role)",
                ct,
                ("@userId", command.CallerUserId),
                ("@organizationId", organizationId),
                ("@role", info.Role.ToString()));
            await ExecuteInTransactionAsync(connection, transaction,
                "UPDATE dbo.Invitation SET AcceptedUtc = @nowUtc WHERE Id = @id",
                ct, ("@nowUtc", command.NowUtc), ("@id", invitationId));
            // Index row retained until expiry: reuse must resolve to
            // 409 already_accepted, not 404 (spec scenario).
            await InsertAuditAsync(
                connection, transaction, command.AcceptedAudit, command.NowUtc, ct);
            await transaction.CommitAsync(ct);
            return AcceptInvitationOutcome.Accepted;
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    private static AcceptInvitationOutcome ClassifyAccept(
        Invitation? invitation, AcceptInvitationCommand command) =>
        invitation is null
            ? AcceptInvitationOutcome.NotFound
            : ClassifyAccept(ToAcceptInfo(invitation), command);

    private static AcceptInvitationOutcome ClassifyAccept(
        InvitationAcceptInfo? info, AcceptInvitationCommand command)
    {
        if (info is null || info.RevokedUtc is not null)
        {
            // Revoked is indistinguishable from unknown (design §3).
            return AcceptInvitationOutcome.NotFound;
        }

        if (info.AcceptedUtc is not null)
        {
            return AcceptInvitationOutcome.AlreadyAccepted;
        }

        if (info.ExpiresUtc <= command.NowUtc)
        {
            return AcceptInvitationOutcome.Expired;
        }

        return string.Equals(
                info.Email, command.CallerEmail, StringComparison.OrdinalIgnoreCase)
            ? AcceptInvitationOutcome.Accepted
            : AcceptInvitationOutcome.EmailMismatch;
    }

    private static InvitationAcceptInfo ToAcceptInfo(Invitation invitation) => new(
        invitation.Id,
        invitation.OrganizationId,
        invitation.Email,
        invitation.Role,
        invitation.ExpiresUtc,
        invitation.AcceptedUtc,
        invitation.RevokedUtc);

    private static async Task<(Guid InvitationId, Guid OrganizationId)?>
        LookupIndexAsync(
            SqlConnection connection,
            SqlTransaction? transaction,
            string tokenHash,
            CancellationToken ct)
    {
        await using var command = new SqlCommand(
            "SELECT InvitationId, OrganizationId FROM dbo.InvitationTokenIndex " +
            "WHERE TokenHash = @tokenHash",
            connection, transaction);
        command.Parameters.AddWithValue("@tokenHash", tokenHash);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? (reader.GetGuid(0), reader.GetGuid(1))
            : null;
    }

    private static async Task InsertAuditAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AuditEntry entry,
        DateTime nowUtc,
        CancellationToken ct)
    {
        await using var command = new SqlCommand(
            "INSERT INTO dbo.AuditLog " +
            "(Id, OrganizationId, UserId, Action, Target, DetailJson, CorrelationId, CreatedUtc) " +
            "VALUES (@id, @organizationId, @userId, @action, @target, @detailJson, " +
            "@correlationId, @createdUtc)",
            connection, transaction);
        command.Parameters.AddWithValue("@id", Guid.NewGuid());
        command.Parameters.AddWithValue("@organizationId", entry.OrganizationId);
        command.Parameters.AddWithValue(
            "@userId", (object?)entry.ActorUserId ?? DBNull.Value);
        command.Parameters.AddWithValue("@action", entry.Action);
        command.Parameters.AddWithValue("@target", entry.Target);
        command.Parameters.AddWithValue(
            "@detailJson", (object?)entry.ToDetailJson() ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "@correlationId", (object?)entry.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("@createdUtc", nowUtc);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteInTransactionAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(ct);
    }
}
