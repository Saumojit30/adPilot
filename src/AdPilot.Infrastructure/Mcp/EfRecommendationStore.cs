using AdPilot.Application.Analytics;
using AdPilot.Application.Mcp;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Mcp;

/// <summary>
/// Recommendation read store (T12 design §5): EF query under the
/// ambient tenant scope, so the global filter + RLS SESSION_CONTEXT
/// confine rows to the token's organization (SEC-2). Read-only;
/// rows arrive with T16 generation. Amounts are decimal strings.
/// </summary>
public sealed class EfRecommendationStore(
    AdPilotDbContext db, ITenantContext tenant) : IRecommendationStore
{
    public async Task<(
        string Currency,
        IReadOnlyList<RecommendationDto> Items,
        int Total)> ListAsync(
        RecommendationStatus status, int limit, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        // Organization is the tenant itself (not RLS-protected); the
        // explicit id comes from verified token claims only.
        var currency = await db.Organizations.AsNoTracking()
            .Where(o => o.Id == organizationId)
            .Select(o => o.ReportingCurrency)
            .FirstOrDefaultAsync(ct) ?? string.Empty;

        var query = db.Recommendations.AsNoTracking()
            .Where(r => r.Status == status);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderBy(r => r.Id)
            .Take(limit)
            .ToListAsync(ct);
        var items = rows.Select(r => new RecommendationDto(
            r.Id,
            r.FromChannel.ToString().ToLowerInvariant(),
            r.ToChannel.ToString().ToLowerInvariant(),
            MetricCalculator.FormatMoney(r.Amount),
            MetricCalculator.FormatMoney(r.ExpectedImpactLow),
            MetricCalculator.FormatMoney(r.ExpectedImpactHigh),
            r.Reason,
            r.Status.ToString().ToLowerInvariant())).ToList();
        return (currency, items, total);
    }
}
