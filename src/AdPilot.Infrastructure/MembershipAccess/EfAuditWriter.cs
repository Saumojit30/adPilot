using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;

namespace AdPilot.Infrastructure.MembershipAccess;

/// <summary>
/// The single audit write door (T4 design §6, scan-enforced: AuditLog
/// entity construction lives only here). Stage adds the row to the
/// ambient DbContext without saving; the caller's mutation SaveChanges
/// commits both or neither (decision 4, fail-closed). Append-only is
/// enforced by the app-login INSERT+SELECT grant (T1); there are no
/// update/delete code paths.
/// </summary>
public sealed class EfAuditWriter(AdPilotDbContext db, TimeProvider clock)
    : IAuditWriter
{
    public object Stage(AuditEntry entry)
    {
        var row = new AuditLog
        {
            Id = Guid.NewGuid(),
            OrganizationId = entry.OrganizationId,
            UserId = entry.ActorUserId,
            Action = entry.Action,
            Target = entry.Target,
            DetailJson = entry.ToDetailJson(),
            CorrelationId = entry.CorrelationId,
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
        };
        db.AuditLogs.Add(row);
        return row;
    }

    public void Unstage(object staged)
    {
        if (staged is AuditLog row)
        {
            db.Entry(row).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        }
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken ct)
    {
        Stage(entry);
        await db.SaveChangesAsync(ct);
    }
}
