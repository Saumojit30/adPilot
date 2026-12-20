using AdPilot.Application.AdAccounts;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.AdAccounts;

/// <summary>
/// Tenant-scoped ad-account reads under the EF global filter — no
/// explicit organization predicate anywhere here; if the filter were
/// missing, the isolation tests would catch it (design §7). The
/// credential column is never selected (FR-2.1).
/// </summary>
public sealed class EfAdAccountStore(AdPilotDbContext db) : IAdAccountStore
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
}
