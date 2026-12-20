using AdPilot.Application.AdAccounts;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.AdAccounts;

/// <summary>
/// Tenant-scoped ad-account persistence under the EF global filter —
/// no explicit organization predicate anywhere here; if the filter
/// were missing, the isolation tests would catch it (design §7). The
/// credential column is never selected into read DTOs (FR-2.1).
/// Mutations stage their audit row in the same SaveChanges
/// (fail-closed, T4 decision 4).
/// </summary>
public sealed class EfAdAccountStore(AdPilotDbContext db, IAuditWriter audit)
    : IAdAccountStore
{
    public async Task<IReadOnlyList<AdAccountDto>> ListAsync(CancellationToken ct)
    {
        var rows = await db.AdAccounts.AsNoTracking()
            .OrderBy(a => a.DisplayName)
            .Select(a => new
            {
                a.Id, a.Channel, a.ExternalAccountId, a.DisplayName,
                a.Currency, a.Status, a.LastSyncUtc, a.LastError,
            })
            .ToListAsync(ct);
        return rows.Select(r => new AdAccountDto(
            r.Id, r.Channel.ToString().ToLowerInvariant(), r.ExternalAccountId,
            r.DisplayName, r.Currency, r.Status.ToString(), r.LastSyncUtc,
            r.LastError)).ToList();
    }

    public async Task<AdAccountDto?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        var row = await db.AdAccounts.AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new
            {
                a.Id, a.Channel, a.ExternalAccountId, a.DisplayName,
                a.Currency, a.Status, a.LastSyncUtc, a.LastError,
            })
            .FirstOrDefaultAsync(ct);
        return row is null
            ? null
            : new AdAccountDto(
                row.Id, row.Channel.ToString().ToLowerInvariant(),
                row.ExternalAccountId, row.DisplayName, row.Currency,
                row.Status.ToString(), row.LastSyncUtc, row.LastError);
    }

    public Task<AdAccount?> FindByExternalAsync(
        Channel channel, string externalAccountId, CancellationToken ct) =>
        db.AdAccounts.AsNoTracking().FirstOrDefaultAsync(
            a => a.Channel == channel
                 && a.ExternalAccountId == externalAccountId, ct);

    public async Task<bool> CreateAsync(
        AdAccount account, AuditEntry auditEntry, CancellationToken ct)
    {
        db.AdAccounts.Add(account);
        var staged = audit.Stage(auditEntry);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // UX_AdAccount_External lost the concurrent-duplicate race.
            db.Entry(account).State = EntityState.Detached;
            audit.Unstage(staged);
            return false;
        }
    }

    public async Task ReconnectAsync(
        Guid id, string encryptedCredential, string displayName,
        string currency, AuditEntry auditEntry, CancellationToken ct)
    {
        var account = await db.AdAccounts.FirstAsync(a => a.Id == id, ct);
        account.EncryptedCredential = encryptedCredential;
        account.DisplayName = displayName;
        account.Currency = currency;
        account.Status = AdAccountStatus.Connected;
        account.LastError = null;
        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
    }

    public async Task<DisconnectOutcome> DisconnectAsync(
        Guid id, bool purge, AuditEntry auditEntry, CancellationToken ct)
    {
        var account = await db.AdAccounts
            .FirstOrDefaultAsync(a => a.Id == id, ct);
        if (account is null)
        {
            return DisconnectOutcome.NotFound;
        }

        if (!purge && account.Status == AdAccountStatus.Disconnected)
        {
            return DisconnectOutcome.AlreadyDisconnected;
        }

        if (purge)
        {
            // Children first (design §5): metrics/anomalies hang off
            // campaigns, raw ingestions off sync runs. FKs cascade,
            // but explicit deletes keep SQLite/SQL Server behaviour
            // identical and the transaction obvious.
            var campaignIds = await db.Campaigns.AsNoTracking()
                .Where(c => c.AdAccountId == id)
                .Select(c => c.Id).ToListAsync(ct);
            var syncRunIds = await db.SyncRuns.AsNoTracking()
                .Where(s => s.AdAccountId == id)
                .Select(s => s.Id).ToListAsync(ct);
            db.DailyCampaignMetrics.RemoveRange(
                await db.DailyCampaignMetrics
                    .Where(m => campaignIds.Contains(m.CampaignId))
                    .ToListAsync(ct));
            db.Anomalies.RemoveRange(
                await db.Anomalies
                    .Where(a => campaignIds.Contains(a.CampaignId))
                    .ToListAsync(ct));
            db.RawIngestions.RemoveRange(
                await db.RawIngestions
                    .Where(r => syncRunIds.Contains(r.SyncRunId))
                    .ToListAsync(ct));
            db.Campaigns.RemoveRange(
                await db.Campaigns
                    .Where(c => c.AdAccountId == id).ToListAsync(ct));
            db.SyncRuns.RemoveRange(
                await db.SyncRuns
                    .Where(s => s.AdAccountId == id).ToListAsync(ct));
            db.AdAccounts.Remove(account);
        }
        else
        {
            account.Status = AdAccountStatus.Disconnected;
            // A disconnected account must not retain a usable secret.
            account.EncryptedCredential = string.Empty;
        }

        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
        return DisconnectOutcome.Done;
    }
}
