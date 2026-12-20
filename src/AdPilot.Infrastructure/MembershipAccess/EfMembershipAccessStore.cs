using System.Data;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.MembershipAccess;

/// <summary>
/// EF implementation of the T4 store over the ambient DbContext.
/// Every query carries the explicit organization predicate (the
/// Membership dual filter alone would union the caller's memberships
/// elsewhere — design §5 caution). Mutations stage their audit row via
/// IAuditWriter inside the same transaction (decision 4). SQLite
/// substitute runs the same code; RLS/filtered-index/race behaviour is
/// CI-only verification.
/// </summary>
public sealed class EfMembershipAccessStore(
    AdPilotDbContext db, IAuditWriter auditWriter) : IMembershipAccessStore
{
    public Task<bool> IsMemberByEmailAsync(
        Guid organizationId, string normalizedEmail, CancellationToken ct) =>
        db.Memberships.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId)
            .Join(
                db.AppUsers.AsNoTracking(),
                m => m.UserId,
                u => u.Id,
                (m, u) => u.Email)
            .AnyAsync(email => email == normalizedEmail, ct);

    public Task<bool> PendingInvitationExistsAsync(
        Guid organizationId, string normalizedEmail, CancellationToken ct) =>
        db.Invitations.AsNoTracking().AnyAsync(
            i => i.OrganizationId == organizationId
                 && i.Email == normalizedEmail
                 && i.AcceptedUtc == null
                 && i.RevokedUtc == null,
            ct);

    public async Task<bool> CreateInvitationAsync(
        Invitation invitation,
        InvitationTokenIndex index,
        AuditEntry audit,
        CancellationToken ct)
    {
        var staged = auditWriter.Stage(audit);
        db.Invitations.Add(invitation);
        db.InvitationTokenIndexes.Add(index);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // Filtered unique pending index (UX_Invitation_Pending) lost
            // a race. Detach everything so no later save flushes it.
            auditWriter.Unstage(staged);
            db.Entry(invitation).State = EntityState.Detached;
            db.Entry(index).State = EntityState.Detached;
            return false;
        }
    }

    public Task<IReadOnlyList<Invitation>> ListPendingInvitationsAsync(
        Guid organizationId, CancellationToken ct) =>
        db.Invitations.AsNoTracking()
            .Where(i => i.OrganizationId == organizationId
                        && i.AcceptedUtc == null
                        && i.RevokedUtc == null)
            .OrderBy(i => i.ExpiresUtc)
            .ToListAsync(ct)
            .ContinueWith(
                t => (IReadOnlyList<Invitation>)t.Result,
                ct, TaskContinuationOptions.None, TaskScheduler.Default);

    public async Task<(InvitationMutationOutcome, Invitation?)> ResendInvitationAsync(
        Guid organizationId,
        Guid invitationId,
        string newTokenHash,
        DateTime newExpiresUtc,
        AuditEntry audit,
        CancellationToken ct)
    {
        var invitation = await LoadInvitationAsync(organizationId, invitationId, ct);
        var outcome = Classify(invitation);
        if (outcome != InvitationMutationOutcome.Done)
        {
            return (outcome, null);
        }

        // Rotate: old hash + index row die, new pair replaces them.
        await DeleteIndexRowsAsync(invitationId, ct);
        invitation!.TokenHash = newTokenHash;
        invitation.ExpiresUtc = newExpiresUtc;
        db.InvitationTokenIndexes.Add(new InvitationTokenIndex
        {
            TokenHash = newTokenHash,
            InvitationId = invitationId,
            OrganizationId = organizationId,
            ExpiresUtc = newExpiresUtc,
        });
        auditWriter.Stage(WithDetail(audit,
            ("email", invitation.Email), ("role", invitation.Role.ToString())));
        await db.SaveChangesAsync(ct);
        return (InvitationMutationOutcome.Done, invitation);
    }

    public async Task<(InvitationMutationOutcome, Invitation?)> RevokeInvitationAsync(
        Guid organizationId,
        Guid invitationId,
        DateTime nowUtc,
        AuditEntry audit,
        CancellationToken ct)
    {
        var invitation = await LoadInvitationAsync(organizationId, invitationId, ct);
        var outcome = Classify(invitation);
        if (outcome != InvitationMutationOutcome.Done)
        {
            return (outcome, null);
        }

        invitation!.RevokedUtc = nowUtc;
        await DeleteIndexRowsAsync(invitationId, ct);
        auditWriter.Stage(WithDetail(audit,
            ("email", invitation.Email), ("role", invitation.Role.ToString())));
        await db.SaveChangesAsync(ct);
        return (InvitationMutationOutcome.Done, invitation);
    }

    public async Task<IReadOnlyList<MemberInfo>> ListMembersAsync(
        Guid organizationId, CancellationToken ct) =>
        await db.Memberships.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId)
            .Join(
                db.AppUsers.AsNoTracking(),
                m => m.UserId,
                u => u.Id,
                (m, u) => new { u.Id, u.Email, u.DisplayName, m.Role })
            .OrderBy(m => m.Email)
            .Select(m => new MemberInfo(m.Id, m.Email, m.DisplayName, m.Role))
            .ToListAsync(ct);

    public Task<MemberMutationOutcome> ChangeMemberRoleAsync(
        Guid organizationId,
        Guid targetUserId,
        Role newRole,
        AuditEntry audit,
        CancellationToken ct) =>
        WithDeadlockRetryAsync(async () =>
        {
            await using var transaction = await db.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var members = await LoadOrgMembershipsAsync(organizationId, ct);
            var target = members.FirstOrDefault(m => m.UserId == targetUserId);
            if (target is null)
            {
                return MemberMutationOutcome.NotFound;
            }

            if (target.Role == newRole)
            {
                // No-op: 200, no audit row (design §5, pinned by tests).
                return MemberMutationOutcome.NoOp;
            }

            if (target.Role == Role.Owner
                && members.Count(m => m.Role == Role.Owner) == 1)
            {
                return MemberMutationOutcome.LastOwner;
            }

            var oldRole = target.Role;
            target.Role = newRole;
            auditWriter.Stage(WithDetail(audit,
                ("oldRole", oldRole.ToString()),
                ("newRole", newRole.ToString())));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return MemberMutationOutcome.Done;
        }, ct);

    public Task<MemberMutationOutcome> RemoveMemberAsync(
        Guid organizationId,
        Guid targetUserId,
        DateTime nowUtc,
        AuditEntry audit,
        CancellationToken ct) =>
        WithDeadlockRetryAsync(async () =>
        {
            await using var transaction = await db.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var members = await LoadOrgMembershipsAsync(organizationId, ct);
            var target = members.FirstOrDefault(m => m.UserId == targetUserId);
            if (target is null)
            {
                return MemberMutationOutcome.NotFound;
            }

            if (target.Role == Role.Owner
                && members.Count(m => m.Role == Role.Owner) == 1)
            {
                return MemberMutationOutcome.LastOwner;
            }

            var email = await db.AppUsers.AsNoTracking()
                .Where(u => u.Id == targetUserId)
                .Select(u => u.Email)
                .FirstOrDefaultAsync(ct);
            db.Memberships.Remove(target);

            // Removal revokes ALL the user's refresh chains in the same
            // transaction (design §5); access-token staleness ≤15 min.
            var liveTokens = await db.RefreshTokens
                .Where(t => t.UserId == targetUserId && t.RevokedUtc == null)
                .ToListAsync(ct);
            foreach (var token in liveTokens)
            {
                token.RevokedUtc = nowUtc;
            }

            auditWriter.Stage(WithDetail(audit,
                ("email", email), ("role", target.Role.ToString())));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return MemberMutationOutcome.Done;
        }, ct);

    public Task<Organization?> GetOrganizationAsync(
        Guid organizationId, CancellationToken ct) =>
        db.Organizations.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == organizationId, ct);

    public async Task<(IReadOnlyList<AuditLog> Items, int Total)> ListAuditLogsAsync(
        Guid organizationId,
        string? action,
        Guid? actorUserId,
        DateTime? fromUtc,
        DateTime? toUtc,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var query = db.AuditLogs.AsNoTracking()
            .Where(a => a.OrganizationId == organizationId);
        if (!string.IsNullOrWhiteSpace(action))
        {
            query = query.Where(a => a.Action == action);
        }

        if (actorUserId is not null)
        {
            query = query.Where(a => a.UserId == actorUserId.Value);
        }

        if (fromUtc is not null)
        {
            query = query.Where(a => a.CreatedUtc >= fromUtc.Value);
        }

        if (toUtc is not null)
        {
            query = query.Where(a => a.CreatedUtc <= toUtc.Value);
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(a => a.CreatedUtc)
            .ThenByDescending(a => a.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);
        return (items, total);
    }

    private Task<Invitation?> LoadInvitationAsync(
        Guid organizationId, Guid invitationId, CancellationToken ct) =>
        db.Invitations.FirstOrDefaultAsync(
            i => i.OrganizationId == organizationId && i.Id == invitationId, ct);

    private static InvitationMutationOutcome Classify(Invitation? invitation) =>
        invitation switch
        {
            null => InvitationMutationOutcome.NotFound,
            { AcceptedUtc: not null } => InvitationMutationOutcome.AlreadyAccepted,
            { RevokedUtc: not null } => InvitationMutationOutcome.AlreadyRevoked,
            _ => InvitationMutationOutcome.Done,
        };

    private async Task DeleteIndexRowsAsync(Guid invitationId, CancellationToken ct)
    {
        var rows = await db.InvitationTokenIndexes
            .Where(i => i.InvitationId == invitationId)
            .ToListAsync(ct);
        db.InvitationTokenIndexes.RemoveRange(rows);
    }

    private Task<List<Membership>> LoadOrgMembershipsAsync(
        Guid organizationId, CancellationToken ct) =>
        db.Memberships
            .Where(m => m.OrganizationId == organizationId)
            .ToListAsync(ct);

    private static AuditEntry WithDetail(
        AuditEntry entry, params (string Key, object? Value)[] extra)
    {
        var detail = entry.Detail is null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?>(entry.Detail);
        foreach (var (key, value) in extra)
        {
            detail[key] = value;
        }

        return entry with { Detail = detail };
    }

    /// <summary>
    /// Serializable last-Owner transactions can deadlock under concurrent
    /// demotions (SQL Server); retry the whole unit so exactly one wins
    /// and ≥1 Owner remains. No-op on SQLite sequential paths.
    /// </summary>
    private async Task<MemberMutationOutcome> WithDeadlockRetryAsync(
        Func<Task<MemberMutationOutcome>> operation, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (SqlException ex) when (ex.Number == 1205 && attempt < 3)
            {
                db.ChangeTracker.Clear();
                await Task.Delay(50 * attempt, ct);
            }
        }
    }
}
