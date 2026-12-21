using AdPilot.Application.Anomalies;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Anomalies;

// T10 evaluation service (design §4/§5): loads one account's (or the
// org's) campaign series in one query, runs the pure detector per
// campaign, and upserts findings under the dedupe key in one
// transaction with audit rows staged fail-closed. Runs inside the
// ambient per-org tenant scope opened by the sync executor / Worker
// sweep; EF filter + RLS are the isolation barriers.

public sealed class EfAnomalyEvaluator(
    AdPilotDbContext db, IAuditWriter audit, TimeProvider clock)
    : IAnomalyEvaluator
{
    public async Task<AnomalyEvaluationReport> EvaluateAccountAsync(
        Guid organizationId, Guid adAccountId,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var campaigns = await db.Campaigns.AsNoTracking()
            .Where(c => c.AdAccountId == adAccountId)
            .ToListAsync(ct);
        // +14d baseline shadow: a restated day enters the baselines
        // of the following 14 evaluated dates (design §4).
        return await EvaluateAsync(
            organizationId, campaigns, from,
            to.AddDays(AnomalyDetector.BaselineDays),
            materializeSnoozes: false, ct);
    }

    public async Task<AnomalyEvaluationReport> SweepOrganizationAsync(
        int days, CancellationToken ct)
    {
        var organizationId = db.CurrentOrganizationId
            ?? throw new InvalidOperationException(
                "Anomaly sweep requires an ambient organization scope.");
        var campaigns = await db.Campaigns.AsNoTracking()
            .Where(c => db.AdAccounts.Any(a =>
                a.Id == c.AdAccountId
                && a.Status == AdAccountStatus.Connected))
            .ToListAsync(ct);
        var latest = await db.DailyCampaignMetrics.AsNoTracking()
            .MaxAsync(m => (DateOnly?)m.MetricDate, ct);
        if (latest is null)
        {
            // Nothing to evaluate; snooze expiry still materializes.
            return await EvaluateAsync(
                organizationId, campaigns,
                DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime),
                DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime),
                materializeSnoozes: true, ct);
        }

        return await EvaluateAsync(
            organizationId, campaigns,
            latest.Value.AddDays(-(days - 1)), latest.Value,
            materializeSnoozes: true, ct);
    }

    private async Task<AnomalyEvaluationReport> EvaluateAsync(
        Guid organizationId,
        IReadOnlyList<Campaign> campaigns,
        DateOnly from,
        DateOnly to,
        bool materializeSnoozes,
        CancellationToken ct)
    {
        try
        {
            return await EvaluateOnceAsync(
                organizationId, campaigns, from, to, materializeSnoozes, ct);
        }
        catch (DbUpdateException ex) when (IsDedupeViolation(ex))
        {
            // Concurrent hook+sweep raced on UX_Anomaly_Dedupe: the
            // loser re-reads and updates (design §5) — never a
            // duplicate, never a 500.
            db.ChangeTracker.Clear();
            return await EvaluateOnceAsync(
                organizationId, campaigns, from, to, materializeSnoozes, ct);
        }
    }

    private async Task<AnomalyEvaluationReport> EvaluateOnceAsync(
        Guid organizationId,
        IReadOnlyList<Campaign> campaigns,
        DateOnly from,
        DateOnly to,
        bool materializeSnoozes,
        CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var sensitivity = await db.Organizations.AsNoTracking()
            .Where(o => o.Id == organizationId)
            .Select(o => o.Sensitivity)
            .FirstOrDefaultAsync(ct);

        var campaignIds = campaigns.Select(c => c.Id).ToList();
        var seriesFrom = from.AddDays(-AnomalyDetector.BaselineDays);
        var metricRows = campaignIds.Count == 0
            ? []
            : await db.DailyCampaignMetrics.AsNoTracking()
                .Where(m => campaignIds.Contains(m.CampaignId)
                            && m.MetricDate >= seriesFrom
                            && m.MetricDate <= to)
                .OrderBy(m => m.MetricDate)
                .ToListAsync(ct);
        var seriesByCampaign = metricRows
            .GroupBy(m => m.CampaignId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<AnomalyDailyPoint>)g.Select(m =>
                    new AnomalyDailyPoint(
                        m.MetricDate,
                        // Reporting spend = Spend x stamped FxRate (T7).
                        m.Spend * m.FxRate,
                        m.Impressions, m.Clicks, m.Conversions)).ToList());

        // Window end caps at the latest metric date (design §4).
        var evalTo = metricRows.Count == 0
            ? from.AddDays(-1)
            : DateOnly.FromDayNumber(Math.Min(
                to.DayNumber, metricRows.Max(m => m.MetricDate).DayNumber));

        var findings = new List<(Campaign Campaign, AnomalyFinding Finding)>();
        var evaluatedDates = new HashSet<(Guid CampaignId, DateOnly Date)>();
        foreach (var campaign in campaigns)
        {
            if (!seriesByCampaign.TryGetValue(campaign.Id, out var series))
            {
                continue;
            }

            foreach (var finding in AnomalyDetector.Evaluate(
                         series, sensitivity, from, evalTo))
            {
                findings.Add((campaign, finding));
            }

            foreach (var date in EvaluatedDates(series, from, evalTo))
            {
                evaluatedDates.Add((campaign.Id, date));
            }
        }

        var existing = await db.Anomalies
            .Where(a => a.MetricDate >= from && a.MetricDate <= evalTo)
            .ToListAsync(ct);
        var existingByKey = existing.ToDictionary(
            a => (a.CampaignId, a.MetricName, a.MetricDate));
        var findingKeys = findings
            .Select(f => (f.Campaign.Id, f.Finding.Metric, f.Finding.Date))
            .ToHashSet();

        var created = 0;
        var updated = 0;
        var autoResolved = 0;

        foreach (var (campaign, finding) in findings)
        {
            var key = (campaign.Id, finding.Metric, finding.Date);
            if (!existingByKey.TryGetValue(key, out var anomaly))
            {
                anomaly = new Anomaly
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = organizationId,
                    CampaignId = campaign.Id,
                    MetricName = finding.Metric,
                    MetricDate = finding.Date,
                    Status = AnomalyStatus.Open,
                };
                ApplyFinding(anomaly, finding);
                db.Anomalies.Add(anomaly);
                existingByKey[key] = anomaly;
                audit.Stage(DetectedAudit(
                    organizationId, campaign, finding, anomaly.Id,
                    escalated: false));
                created++;
            }
            else if (AnomalyMapping.EffectiveStatus(anomaly, nowUtc)
                     == AnomalyStatus.Open)
            {
                // Restated data updates an Open alert in place;
                // audit only on severity escalation (design §5).
                var escalated = finding.Severity > anomaly.Severity;
                ApplyFinding(anomaly, finding);
                anomaly.Status = AnomalyStatus.Open;
                anomaly.SnoozedUntilUtc = null;
                if (escalated)
                {
                    audit.Stage(DetectedAudit(
                        organizationId, campaign, finding, anomaly.Id,
                        escalated: true));
                }

                updated++;
            }

            // Acknowledged/Snoozed/Dismissed: untouched, ever, for
            // that date — dismissal is a false-positive label.
        }

        // Restatement cleared the condition: auto-resolve Open
        // alerts on evaluated dates with no finding (design §5).
        foreach (var anomaly in existing)
        {
            if (AnomalyMapping.EffectiveStatus(anomaly, nowUtc)
                    != AnomalyStatus.Open
                || findingKeys.Contains(
                    (anomaly.CampaignId, anomaly.MetricName, anomaly.MetricDate))
                || !evaluatedDates.Contains(
                    (anomaly.CampaignId, anomaly.MetricDate)))
            {
                continue;
            }

            anomaly.Status = AnomalyStatus.Dismissed;
            anomaly.ResolvedBy = null;
            anomaly.ResolvedUtc = nowUtc;
            anomaly.SnoozedUntilUtc = null;
            audit.Stage(AuditEntry.Create(
                organizationId, actorUserId: null,
                AuditActions.AnomalyAutoResolved,
                anomaly.Id.ToString(), RequestAuditContext.None,
                ("metric", anomaly.MetricName.ToString()),
                ("campaignId", anomaly.CampaignId.ToString()),
                ("metricDate",
                    anomaly.MetricDate.ToString("yyyy-MM-dd"))));
            autoResolved++;
        }

        if (materializeSnoozes)
        {
            var expired = await db.Anomalies
                .Where(a => a.Status == AnomalyStatus.Snoozed
                            && a.SnoozedUntilUtc <= nowUtc)
                .ToListAsync(ct);
            foreach (var anomaly in expired)
            {
                // Already handled above when in the sweep window.
                if (anomaly.Status == AnomalyStatus.Snoozed)
                {
                    anomaly.Status = AnomalyStatus.Open;
                    anomaly.SnoozedUntilUtc = null;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return new AnomalyEvaluationReport(
            campaigns.Count, created, updated, autoResolved);
    }

    private static void ApplyFinding(Anomaly anomaly, AnomalyFinding finding)
    {
        // Gates were evaluated pre-rounding; storage rounds once
        // AwayFromZero at decimal(18,4) (design §2, T6 rule).
        anomaly.Observed = Round4(finding.Observed);
        anomaly.Expected = Round4(finding.Expected);
        anomaly.Score = Round4(finding.Score);
        anomaly.Severity = finding.Severity;
        anomaly.Explanation = finding.Explanation;
    }

    private static decimal Round4(decimal value) =>
        decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    private static AuditEntry DetectedAudit(
        Guid organizationId, Campaign campaign, AnomalyFinding finding,
        Guid anomalyId, bool escalated) =>
        AuditEntry.Create(
            organizationId, actorUserId: null,
            AuditActions.AnomalyDetected,
            anomalyId.ToString(), RequestAuditContext.None,
            ("metric", finding.Metric.ToString()),
            ("campaignId", campaign.Id.ToString()),
            ("severity", finding.Severity.ToString()),
            ("observed", AnomalyMapping.DecimalString(Round4(finding.Observed))),
            ("expected", AnomalyMapping.DecimalString(Round4(finding.Expected))),
            ("escalated", escalated));

    /// <summary>
    /// Dates the detector actually scored (present in series with a
    /// sufficient baseline) — auto-resolve only applies to these, so
    /// a warm-up date never clears an alert by absence of evidence.
    /// </summary>
    private static IEnumerable<DateOnly> EvaluatedDates(
        IReadOnlyList<AnomalyDailyPoint> series, DateOnly from, DateOnly to)
    {
        var dates = series.Select(p => p.Date).ToHashSet();
        foreach (var date in dates.Where(d => d >= from && d <= to))
        {
            var baselineDays = 0;
            for (var offset = AnomalyDetector.BaselineDays; offset >= 1; offset--)
            {
                if (dates.Contains(date.AddDays(-offset)))
                {
                    baselineDays++;
                }
            }

            if (baselineDays >= AnomalyDetector.MinimumBaselineDays)
            {
                yield return date;
            }
        }
    }

    private static bool IsDedupeViolation(DbUpdateException ex)
    {
        for (var inner = ex.InnerException; inner is not null;
             inner = inner.InnerException)
        {
            if (inner.Message.Contains(
                    "UX_Anomaly_Dedupe", StringComparison.OrdinalIgnoreCase)
                || inner.Message.Contains(
                    "UNIQUE constraint failed: Anomaly",
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
