using System.Globalization;
using AdPilot.Application.Anomalies;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Anomalies;

// T10 persistence (design §5/§6): list + lifecycle over the ambient
// DbContext (EF tenant filter + RLS backstop), audit staged in the
// same transaction (fail-closed). Decimal strings formatted once
// here, invariant, 4dp matching decimal(18,4) storage.

public sealed class EfAnomalyStore(AdPilotDbContext db, IAuditWriter audit)
    : IAnomalyStore
{
    public async Task<(IReadOnlyList<AnomalyDto> Items, int Total)> ListAsync(
        AnomalyListQuery query, DateTime nowUtc, CancellationToken ct)
    {
        var anomalies = db.Anomalies.AsNoTracking();
        if (query.Status is { } status)
        {
            // Lazy snooze expiry (design §6): an expired snooze reads
            // as Open, so filters match the effective status.
            anomalies = status switch
            {
                AnomalyStatus.Open => anomalies.Where(a =>
                    a.Status == AnomalyStatus.Open
                    || (a.Status == AnomalyStatus.Snoozed
                        && a.SnoozedUntilUtc <= nowUtc)),
                AnomalyStatus.Snoozed => anomalies.Where(a =>
                    a.Status == AnomalyStatus.Snoozed
                    && a.SnoozedUntilUtc > nowUtc),
                _ => anomalies.Where(a => a.Status == status),
            };
        }

        if (query.Severity is { } severity)
        {
            anomalies = anomalies.Where(a => a.Severity == severity);
        }

        if (query.From is { } from && query.To is { } to)
        {
            anomalies = anomalies.Where(
                a => a.MetricDate >= from && a.MetricDate <= to);
        }

        if (query.CampaignId is { } campaignId)
        {
            anomalies = anomalies.Where(a => a.CampaignId == campaignId);
        }

        var total = await anomalies.CountAsync(ct);
        var rows = await anomalies
            .OrderByDescending(a => a.MetricDate)
            .ThenByDescending(a => a.Severity == Severity.High ? 2
                : a.Severity == Severity.Medium ? 1 : 0)
            .ThenBy(a => a.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Join(
                db.Campaigns.AsNoTracking(),
                a => a.CampaignId,
                c => c.Id,
                (a, c) => new { Anomaly = a, Campaign = c })
            .ToListAsync(ct);
        var items = rows
            .Select(r => AnomalyMapping.ToDto(r.Anomaly, r.Campaign, nowUtc))
            .ToList();
        return (items, total);
    }

    public async Task<(AnomalyMutationOutcome Outcome, AnomalyDto? Anomaly)>
        TransitionAsync(
            Guid anomalyId,
            AnomalyStatus target,
            DateTime? snoozedUntilUtc,
            Guid actorUserId,
            DateTime nowUtc,
            AuditEntry auditEntry,
            CancellationToken ct)
    {
        var anomaly = await db.Anomalies
            .FirstOrDefaultAsync(a => a.Id == anomalyId, ct);
        if (anomaly is null)
        {
            // Unknown and cross-tenant ids are indistinguishable:
            // the tenant filter already removed the other org's row.
            return (AnomalyMutationOutcome.NotFound, null);
        }

        if (anomaly.Status == AnomalyStatus.Dismissed
            && target != AnomalyStatus.Dismissed)
        {
            return (AnomalyMutationOutcome.AlreadyDismissed, null);
        }

        var campaign = await db.Campaigns.AsNoTracking()
            .FirstAsync(c => c.Id == anomaly.CampaignId, ct);

        // Idempotent repeats: no state change, no second audit row.
        var alreadyThere = anomaly.Status == target
            && (target != AnomalyStatus.Snoozed
                || anomaly.SnoozedUntilUtc == snoozedUntilUtc);
        if (alreadyThere)
        {
            return (AnomalyMutationOutcome.Done,
                AnomalyMapping.ToDto(anomaly, campaign, nowUtc));
        }

        anomaly.Status = target;
        anomaly.ResolvedBy = actorUserId;
        anomaly.ResolvedUtc = nowUtc;
        anomaly.SnoozedUntilUtc = target == AnomalyStatus.Snoozed
            ? snoozedUntilUtc
            : null;
        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
        return (AnomalyMutationOutcome.Done,
            AnomalyMapping.ToDto(anomaly, campaign, nowUtc));
    }
}

internal static class AnomalyMapping
{
    public static AnomalyDto ToDto(
        Anomaly anomaly, Campaign campaign, DateTime nowUtc) => new(
        anomaly.Id,
        anomaly.CampaignId,
        campaign.Name,
        campaign.Channel.ToString().ToLowerInvariant(),
        MetricName(anomaly.MetricName),
        anomaly.MetricDate,
        DecimalString(anomaly.Observed),
        DecimalString(anomaly.Expected),
        DecimalString(anomaly.Score),
        anomaly.Severity.ToString(),
        EffectiveStatus(anomaly, nowUtc).ToString(),
        anomaly.Explanation,
        anomaly.SnoozedUntilUtc,
        anomaly.ResolvedBy,
        anomaly.ResolvedUtc);

    public static AnomalyStatus EffectiveStatus(
        Anomaly anomaly, DateTime nowUtc) =>
        anomaly.Status == AnomalyStatus.Snoozed
        && anomaly.SnoozedUntilUtc <= nowUtc
            ? AnomalyStatus.Open
            : anomaly.Status;

    public static string DecimalString(decimal value) =>
        value.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string MetricName(MetricName metric) => metric switch
    {
        Domain.MetricName.Spend => "spend",
        Domain.MetricName.Ctr => "ctr",
        Domain.MetricName.Conversions => "conversions",
        _ => metric.ToString().ToLowerInvariant(),
    };
}
