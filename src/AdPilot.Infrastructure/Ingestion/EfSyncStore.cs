using System.Text.Json;
using AdPilot.Application.Connectors;
using AdPilot.Application.Ingestion;
using AdPilot.Application.MembershipAccess;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Ingestion;

// T6 persistence (design §4/§5): everything under the ambient tenant
// scope + EF global filter (RLS is the second barrier in CI). Metric
// upsert is EF batch over raw MERGE — 360 rows/account, guard reuse,
// SQLite honesty; MERGE is the recorded scale path (design §4).
// Audit rows stage in the same SaveChanges as their mutation
// (fail-closed).

public sealed class EfSyncStore(AdPilotDbContext db, IAuditWriter audit)
    : ISyncStore
{
    private static readonly JsonSerializerOptions JsonOptions = new();

    public async Task<IReadOnlyList<Guid>> ListOrganizationIdsAsync(
        CancellationToken ct) =>
        await db.Organizations.AsNoTracking()
            .OrderBy(o => o.CreatedUtc).Select(o => o.Id).ToListAsync(ct);

    public Task<AdAccount?> FindAccountAsync(Guid adAccountId, CancellationToken ct) =>
        db.AdAccounts.FirstOrDefaultAsync(a => a.Id == adAccountId, ct);

    public async Task<IReadOnlyList<AdAccount>> ListAccountsAsync(
        CancellationToken ct) =>
        await db.AdAccounts.OrderBy(a => a.DisplayName).ToListAsync(ct);

    public async Task<string?> GetReportingCurrencyAsync(
        Guid organizationId, CancellationToken ct) =>
        await db.Organizations.AsNoTracking()
            .Where(o => o.Id == organizationId)
            .Select(o => o.ReportingCurrency)
            .FirstOrDefaultAsync(ct);

    public Task<SyncRun?> FindActiveRunAsync(Guid adAccountId, CancellationToken ct) =>
        db.SyncRuns.AsNoTracking()
            .Where(r => r.AdAccountId == adAccountId
                        && (r.Status == SyncRunStatus.Queued
                            || r.Status == SyncRunStatus.Running))
            .OrderBy(r => r.StartedUtc)
            .FirstOrDefaultAsync(ct);

    public async Task<bool> CreateQueuedRunAsync(
        SyncRun run, AuditEntry auditEntry, CancellationToken ct)
    {
        db.SyncRuns.Add(run);
        var staged = audit.Stage(auditEntry);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // UX_SyncRun_ActivePerAccount lost the concurrent race.
            db.Entry(run).State = EntityState.Detached;
            audit.Unstage(staged);
            return false;
        }
    }

    public async Task<(IReadOnlyList<SyncRun> Items, int Total)> ListRunsAsync(
        Guid adAccountId, int page, int pageSize, CancellationToken ct)
    {
        var query = db.SyncRuns.AsNoTracking()
            .Where(r => r.AdAccountId == adAccountId);
        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(r => r.StartedUtc)
            .ThenByDescending(r => r.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);
        return (items, total);
    }

    public async Task<DateOnly?> LastSuccessfulToDateAsync(
        Guid adAccountId, CancellationToken ct) =>
        await db.SyncRuns.AsNoTracking()
            .Where(r => r.AdAccountId == adAccountId
                        && r.Status == SyncRunStatus.Succeeded)
            .OrderByDescending(r => r.ToDate)
            .Select(r => (DateOnly?)r.ToDate)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Guid>> ListQueuedRunIdsAsync(
        CancellationToken ct) =>
        await db.SyncRuns.AsNoTracking()
            .Where(r => r.Status == SyncRunStatus.Queued)
            .OrderBy(r => r.StartedUtc)
            .Select(r => r.Id).ToListAsync(ct);

    public Task<SyncRun?> FindRunAsync(Guid syncRunId, CancellationToken ct) =>
        db.SyncRuns.FirstOrDefaultAsync(r => r.Id == syncRunId, ct);

    public async Task<bool> ClaimRunAsync(
        Guid syncRunId, DateTime nowUtc, CancellationToken ct)
    {
        // Conditional update: only a still-Queued run can be claimed;
        // the loser of a claim race updates zero rows (design §5).
        // The tenant query filter scopes this to the ambient org.
        var updated = await db.SyncRuns
            .Where(r => r.Id == syncRunId && r.Status == SyncRunStatus.Queued)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(r => r.Status, SyncRunStatus.Running)
                    .SetProperty(r => r.StartedUtc, nowUtc),
                ct);
        if (updated == 1)
        {
            // Keep any tracked copy consistent with the claim.
            var tracked = db.ChangeTracker.Entries<SyncRun>()
                .FirstOrDefault(e => e.Entity.Id == syncRunId)?.Entity;
            if (tracked is not null)
            {
                tracked.Status = SyncRunStatus.Running;
                tracked.StartedUtc = nowUtc;
            }
        }

        return updated == 1;
    }

    public async Task<int> ReclaimStaleRunsAsync(
        DateTime nowUtc, TimeSpan timeout, CancellationToken ct)
    {
        var cutoff = nowUtc - timeout;
        var stale = await db.SyncRuns
            .Where(r => r.Status == SyncRunStatus.Running
                        && r.StartedUtc < cutoff)
            .ToListAsync(ct);
        foreach (var run in stale)
        {
            run.Status = SyncRunStatus.Failed;
            run.FinishedUtc = nowUtc;
            run.Error = "worker interrupted";
            var account = await db.AdAccounts
                .FirstOrDefaultAsync(a => a.Id == run.AdAccountId, ct);
            if (account is not null
                && account.Status != AdAccountStatus.Disconnected)
            {
                account.LastError = "worker interrupted";
            }

            audit.Stage(AuditEntry.Create(
                run.OrganizationId, null,
                AuditActions.AdAccountSyncFailed, run.AdAccountId.ToString(),
                RequestAuditContext.None,
                ("syncRunId", run.Id.ToString()),
                ("error", "worker interrupted"),
                ("reclaimed", true)));
        }

        if (stale.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return stale.Count;
    }

    public async Task<IReadOnlyDictionary<string, Guid>> UpsertCampaignsAsync(
        AdAccount account, IReadOnlyList<ChannelCampaign> campaigns,
        CancellationToken ct)
    {
        var existing = await db.Campaigns
            .Where(c => c.AdAccountId == account.Id)
            .ToDictionaryAsync(c => c.ExternalCampaignId, ct);
        foreach (var channelCampaign in campaigns)
        {
            if (existing.TryGetValue(
                    channelCampaign.ExternalCampaignId, out var campaign))
            {
                campaign.Name = channelCampaign.Name;
                campaign.Status = channelCampaign.Status;
                campaign.DailyBudget = channelCampaign.DailyBudget;
                campaign.Channel = account.Channel;
            }
            else
            {
                campaign = new Campaign
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = account.OrganizationId,
                    AdAccountId = account.Id,
                    Channel = account.Channel,
                    ExternalCampaignId = channelCampaign.ExternalCampaignId,
                    Name = channelCampaign.Name,
                    Status = channelCampaign.Status,
                    DailyBudget = channelCampaign.DailyBudget,
                };
                db.Campaigns.Add(campaign);
                existing[channelCampaign.ExternalCampaignId] = campaign;
            }
        }

        await db.SaveChangesAsync(ct);
        return existing.ToDictionary(
            pair => pair.Key, pair => pair.Value.Id);
    }

    public async Task<IReadOnlyDictionary<string, Guid>> GetCampaignIdsAsync(
        Guid adAccountId, CancellationToken ct) =>
        await db.Campaigns.AsNoTracking()
            .Where(c => c.AdAccountId == adAccountId)
            .ToDictionaryAsync(c => c.ExternalCampaignId, c => c.Id, ct);

    public async Task SaveRawPageAsync(
        Guid syncRunId, IReadOnlyList<RawDailyMetric> page,
        DateTime receivedUtc, CancellationToken ct)
    {
        if (page.Count == 0)
        {
            return;
        }

        // Envelope preserves campaign/date/channel per row so replay
        // needs nothing but the stored pages (decision 5).
        var envelope = page.Select(row => new RawEnvelopeRow(
            row.Channel.ToString(), row.ExternalCampaignId,
            row.Date.ToString("yyyy-MM-dd"), row.PayloadJson)).ToList();
        db.RawIngestions.Add(new RawIngestion
        {
            Id = Guid.NewGuid(),
            SyncRunId = syncRunId,
            PayloadJson = JsonSerializer.Serialize(envelope, JsonOptions),
            ReceivedUtc = receivedUtc,
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<RawDailyMetric>> LoadRawRowsAsync(
        Guid syncRunId, CancellationToken ct)
    {
        var pages = await db.RawIngestions.AsNoTracking()
            .Where(r => r.SyncRunId == syncRunId)
            .OrderBy(r => r.ReceivedUtc)
            .Select(r => r.PayloadJson)
            .ToListAsync(ct);
        var rows = new List<RawDailyMetric>();
        foreach (var page in pages)
        {
            var envelope = JsonSerializer.Deserialize<List<RawEnvelopeRow>>(
                page, JsonOptions) ?? [];
            rows.AddRange(envelope.Select(row => new RawDailyMetric(
                Enum.Parse<Channel>(row.Channel),
                row.ExternalCampaignId,
                DateOnly.ParseExact(
                    row.Date, "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture),
                row.PayloadJson)));
        }

        return rows;
    }

    public async Task<int> CompleteRunSuccessAsync(
        SyncRun run, AdAccount account,
        IReadOnlyList<StampedMetric> rows,
        IReadOnlyDictionary<string, Guid> campaignIds,
        AuditEntry auditEntry, DateTime finishedUtc, CancellationToken ct)
    {
        var campaignIdSet = campaignIds.Values.ToHashSet();
        var existing = await db.DailyCampaignMetrics
            .Where(m => campaignIdSet.Contains(m.CampaignId)
                        && m.MetricDate >= run.FromDate
                        && m.MetricDate <= run.ToDate)
            .ToDictionaryAsync(m => (m.CampaignId, m.MetricDate), ct);

        foreach (var stamped in rows)
        {
            var metric = stamped.Metric;
            if (!campaignIds.TryGetValue(
                    metric.ExternalCampaignId, out var campaignId))
            {
                throw new DataQualityException(
                    $"Metric row references unknown campaign " +
                    $"{metric.ExternalCampaignId}.");
            }

            if (existing.TryGetValue(
                    (campaignId, metric.Date), out var row))
            {
                // Overwrite in place: restated values replace, row
                // count invariant under re-sync (FR-3.3).
                row.Spend = metric.Spend;
                row.Currency = metric.Currency;
                row.FxRate = stamped.FxRate;
                row.Impressions = metric.Impressions;
                row.Clicks = metric.Clicks;
                row.Conversions = metric.Conversions;
                row.ConversionValue = metric.ConversionValue;
                row.SyncRunId = run.Id;
                row.LoadedUtc = finishedUtc;
            }
            else
            {
                db.DailyCampaignMetrics.Add(new DailyCampaignMetric
                {
                    OrganizationId = run.OrganizationId,
                    CampaignId = campaignId,
                    MetricDate = metric.Date,
                    Spend = metric.Spend,
                    Currency = metric.Currency,
                    FxRate = stamped.FxRate,
                    Impressions = metric.Impressions,
                    Clicks = metric.Clicks,
                    Conversions = metric.Conversions,
                    ConversionValue = metric.ConversionValue,
                    SyncRunId = run.Id,
                    LoadedUtc = finishedUtc,
                });
            }
        }

        run.Status = SyncRunStatus.Succeeded;
        run.FinishedUtc = finishedUtc;
        run.RowsUpserted = rows.Count;
        run.Error = null;
        // Health (FR-2.4): lastSyncUtc is last SUCCESS only; an Error
        // account that syncs recovers to Connected (design §7).
        account.LastSyncUtc = finishedUtc;
        account.LastError = null;
        if (account.Status == AdAccountStatus.Error)
        {
            account.Status = AdAccountStatus.Connected;
        }

        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    public async Task FailRunAsync(
        SyncRun run, AdAccount account, string error,
        bool markAccountError, AuditEntry auditEntry,
        DateTime finishedUtc, CancellationToken ct)
    {
        // Isolation (CI sync poisoning, 2026-12-21): this runs on
        // the same scoped context as the failed attempt. If
        // CompleteRunSuccessAsync threw on SaveChanges, its pending
        // metric/audit inserts are still tracked — saving the
        // failure would retry them, throw again, and strand the
        // run Running until stale reclaim, poisoning the account
        // (QueueAsync keeps returning the active run). Clear the
        // tracker and re-fetch fresh copies so recording the
        // failure can only write the failure.
        var runId = run.Id;
        var accountId = account.Id;
        db.ChangeTracker.Clear();

        var freshRun = await db.SyncRuns
            .FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (freshRun is null)
        {
            return;
        }

        freshRun.Status = SyncRunStatus.Failed;
        freshRun.FinishedUtc = finishedUtc;
        freshRun.Error = Truncate(error, 1000);

        var freshAccount = await db.AdAccounts
            .FirstOrDefaultAsync(a => a.Id == accountId, ct);
        if (freshAccount is not null
            && freshAccount.Status != AdAccountStatus.Disconnected)
        {
            freshAccount.LastError = Truncate(error, 1000);
            if (markAccountError)
            {
                freshAccount.Status = AdAccountStatus.Error;
            }
        }

        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> PurgeRawAsync(DateTime cutoffUtc, CancellationToken ct) =>
        await db.RawIngestions
            .Where(r => r.ReceivedUtc < cutoffUtc)
            .ExecuteDeleteAsync(ct);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private sealed record RawEnvelopeRow(
        string Channel, string ExternalCampaignId, string Date,
        string PayloadJson);
}
