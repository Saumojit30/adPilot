using AdPilot.Application.Identity;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Identity;

// EF-backed identity stores. AppUser/RefreshToken are not tenant-owned,
// so no RLS/session context is involved here (design.md §5).

public sealed class EfUserStore(AdPilotDbContext db) : IUserStore
{
    public Task<AppUser?> FindByEmailAsync(string normalizedEmail, CancellationToken ct) =>
        db.AppUsers.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, ct);

    public Task<AppUser?> FindByIdAsync(Guid id, CancellationToken ct) =>
        db.AppUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task<bool> AddAsync(AppUser user, CancellationToken ct)
    {
        db.AppUsers.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // Unique email index (UX_AppUser_Email) lost the race.
            db.Entry(user).State = EntityState.Detached;
            return false;
        }
    }

    public async Task UpdatePasswordHashAsync(
        Guid userId, string passwordHash, CancellationToken ct)
    {
        var user = await db.AppUsers.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is not null)
        {
            user.PasswordHash = passwordHash;
            await db.SaveChangesAsync(ct);
        }
    }
}

public sealed class EfRefreshTokenStore(AdPilotDbContext db) : IRefreshTokenStore
{
    public async Task AddAsync(RefreshToken token, CancellationToken ct)
    {
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync(ct);
    }

    public Task<RefreshToken?> FindByHashAsync(string tokenHash, CancellationToken ct) =>
        db.RefreshTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    public async Task<bool> RotateAsync(
        RefreshToken current, RefreshToken successor, DateTime nowUtc, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var tracked = await db.RefreshTokens
            .FirstOrDefaultAsync(t => t.Id == current.Id, ct);
        if (tracked is null || tracked.RevokedUtc is not null ||
            tracked.ReplacedById is not null)
        {
            return false;
        }

        db.RefreshTokens.Add(successor);
        tracked.RevokedUtc = nowUtc;
        tracked.ReplacedById = successor.Id;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task RevokeAsync(RefreshToken token, DateTime nowUtc, CancellationToken ct)
    {
        var tracked = await db.RefreshTokens
            .FirstOrDefaultAsync(t => t.Id == token.Id, ct);
        if (tracked is not null && tracked.RevokedUtc is null)
        {
            tracked.RevokedUtc = nowUtc;
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task RevokeChainAsync(
        RefreshToken start, DateTime nowUtc, CancellationToken ct)
    {
        // Walk the ReplacedById chain from the presented token to the
        // current one, revoking everything still live (ADR-005).
        var currentId = (Guid?)start.Id;
        var visited = new HashSet<Guid>();
        while (currentId is not null && visited.Add(currentId.Value))
        {
            var tracked = await db.RefreshTokens
                .FirstOrDefaultAsync(t => t.Id == currentId.Value, ct);
            if (tracked is null)
            {
                break;
            }

            tracked.RevokedUtc ??= nowUtc;
            currentId = tracked.ReplacedById;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task RevokeAllForUserAsync(
        Guid userId, DateTime nowUtc, CancellationToken ct)
    {
        var live = await db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedUtc == null)
            .ToListAsync(ct);
        foreach (var token in live)
        {
            token.RevokedUtc = nowUtc;
        }

        await db.SaveChangesAsync(ct);
    }
}
