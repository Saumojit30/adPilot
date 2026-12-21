using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Reports;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Reports;

// T14 persistence (design §3/§4): everything under the ambient
// tenant scope + EF global filter (RLS is the second barrier in
// CI). Audit rows stage in the same SaveChanges as their mutation
// (fail-closed). Content/citations/violations persist verbatim
// from the T13 envelope — never reformatted (forbidden shortcuts).

public sealed class EfReportStore(AdPilotDbContext db, IAuditWriter audit)
    : IReportStore
{
    public async Task QueueAsync(
        Report report, AuditEntry auditEntry, CancellationToken ct)
    {
        db.Reports.Add(report);
        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
    }

    public async Task<(IReadOnlyList<ReportListItemDto> Items, int Total)>
        ListAsync(ReportStatus? status, int page, int pageSize, CancellationToken ct)
    {
        var reports = db.Reports.AsNoTracking();
        if (status is { } filter)
        {
            reports = reports.Where(r => r.Status == filter);
        }

        var total = await reports.CountAsync(ct);
        var rows = await reports
            .OrderByDescending(r => r.CreatedUtc)
            .ThenByDescending(r => r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Join(
                db.AppUsers.AsNoTracking(),
                r => r.RequestedBy,
                u => u.Id,
                (r, u) => new { Report = r, RequesterName = u.DisplayName })
            .ToListAsync(ct);
        var items = rows.Select(row => new ReportListItemDto(
            row.Report.Id,
            row.Report.Status.ToString(),
            row.Report.Prompt,
            row.Report.FromDate,
            row.Report.ToDate,
            row.Report.RequestedBy,
            row.RequesterName,
            row.Report.CreatedUtc,
            row.Report.CompletedUtc)).ToList();
        return (items, total);
    }

    public async Task<ReportDetailDto?> FindDetailAsync(
        Guid reportId, CancellationToken ct)
    {
        var row = await db.Reports.AsNoTracking()
            .Where(r => r.Id == reportId)
            .Join(
                db.AppUsers.AsNoTracking(),
                r => r.RequestedBy,
                u => u.Id,
                (r, u) => new { Report = r, RequesterName = u.DisplayName })
            .FirstOrDefaultAsync(ct);
        if (row is null)
        {
            // Unknown and cross-tenant ids are indistinguishable:
            // the tenant filter already removed the other org's row.
            return null;
        }

        var report = row.Report;
        var completed = report.Status == ReportStatus.Completed;
        return new ReportDetailDto(
            report.Id,
            report.Status.ToString(),
            report.Prompt,
            report.FromDate,
            report.ToDate,
            report.RequestedBy,
            row.RequesterName,
            report.CreatedUtc,
            report.CompletedUtc,
            // Failed content is withheld even if a row somehow has
            // some: only Completed presents content (spec scenario).
            completed ? report.ContentMarkdown : null,
            ParseCitations(report.CitationsJson),
            report.ModelName,
            report.PromptVersion,
            report.FailureReason,
            ParseViolations(report.ViolationsJson));
    }

    public async Task<IReadOnlyList<ReportToolCallDto>?> ListToolCallsAsync(
        Guid reportId, CancellationToken ct)
    {
        var exists = await db.Reports.AsNoTracking()
            .AnyAsync(r => r.Id == reportId, ct);
        if (!exists)
        {
            return null;
        }

        var rows = await db.ReportToolCalls.AsNoTracking()
            .Where(t => t.ReportId == reportId)
            .OrderBy(t => t.Sequence)
            .ToListAsync(ct);
        return rows.Select(t => new ReportToolCallDto(
            t.Sequence.ToString(),
            t.ToolName,
            ParseJson(t.ArgumentsJson),
            t.RowCount,
            t.LatencyMs,
            t.Outcome)).ToList();
    }

    public async Task<ReportExport?> FindExportAsync(
        Guid reportId, CancellationToken ct)
    {
        var report = await db.Reports.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == reportId, ct);
        return report is null
            ? null
            : new ReportExport(
                report.Status,
                report.ContentMarkdown,
                ParseCitations(report.CitationsJson),
                report.FromDate,
                report.ToDate);
    }

    public async Task<IReadOnlyList<Guid>> ListOrganizationIdsAsync(
        CancellationToken ct) =>
        await db.Organizations.AsNoTracking()
            .OrderBy(o => o.CreatedUtc).Select(o => o.Id).ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> ListQueuedReportIdsAsync(
        CancellationToken ct) =>
        await db.Reports.AsNoTracking()
            .Where(r => r.Status == ReportStatus.Queued)
            .OrderBy(r => r.CreatedUtc)
            .Select(r => r.Id).ToListAsync(ct);

    public async Task<bool> ClaimAsync(
        Guid reportId, DateTime nowUtc, CancellationToken ct)
    {
        // Conditional update: only a still-Queued report can be
        // claimed; the loser of a claim race updates zero rows.
        // The tenant query filter scopes this to the ambient org.
        var updated = await db.Reports
            .Where(r => r.Id == reportId && r.Status == ReportStatus.Queued)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(r => r.Status, ReportStatus.Running)
                    .SetProperty(r => r.StartedUtc, nowUtc)
                    .SetProperty(r => r.Attempts, r => r.Attempts + 1),
                ct);
        if (updated == 1)
        {
            var tracked = db.ChangeTracker.Entries<Report>()
                .FirstOrDefault(e => e.Entity.Id == reportId)?.Entity;
            if (tracked is not null)
            {
                tracked.Status = ReportStatus.Running;
                tracked.StartedUtc = nowUtc;
                tracked.Attempts += 1;
            }
        }

        return updated == 1;
    }

    public async Task<(int Requeued, int Failed)> ReclaimStaleAsync(
        DateTime nowUtc, TimeSpan timeout, int maxAttempts,
        CancellationToken ct)
    {
        var cutoff = nowUtc - timeout;
        var stale = await db.Reports
            .Where(r => r.Status == ReportStatus.Running
                        && r.StartedUtc != null
                        && r.StartedUtc < cutoff)
            .ToListAsync(ct);
        var requeued = 0;
        var failed = 0;
        foreach (var report in stale)
        {
            if (report.Attempts >= maxAttempts)
            {
                report.Status = ReportStatus.Failed;
                report.FailureReason = "generation_timeout";
                report.CompletedUtc = nowUtc;
                audit.Stage(AuditEntry.Create(
                    report.OrganizationId, null,
                    AuditActions.ReportFailed, report.Id.ToString(),
                    RequestAuditContext.None,
                    ("requestedBy", report.RequestedBy.ToString()),
                    ("failureReason", "generation_timeout"),
                    ("attempts", report.Attempts),
                    ("reclaimed", true)));
                failed++;
            }
            else
            {
                report.Status = ReportStatus.Queued;
                report.StartedUtc = null;
                requeued++;
            }
        }

        if (stale.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return (requeued, failed);
    }

    public Task<Report?> FindReportAsync(Guid reportId, CancellationToken ct) =>
        db.Reports.FirstOrDefaultAsync(r => r.Id == reportId, ct);

    public async Task<Role?> FindMembershipRoleAsync(
        Guid userId, CancellationToken ct)
    {
        // Ambient org scope: the Membership dual-predicate filter
        // (org OR user) plus this user predicate reads exactly the
        // requester's membership in this organization.
        var membership = await db.Memberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == userId, ct);
        return membership?.Role;
    }

    public async Task<bool> PersistOutcomeAsync(
        Guid reportId,
        AiGenerateOutcome outcome,
        DateTime nowUtc,
        AuditEntry auditEntry,
        CancellationToken ct)
    {
        var report = await db.Reports
            .FirstOrDefaultAsync(r => r.Id == reportId, ct);
        if (report is null || report.Status != ReportStatus.Running)
        {
            // Reclaimed/terminal meanwhile: another attempt owns the
            // outcome — never overwrite, never duplicate citations.
            return false;
        }

        report.Status = outcome.Completed
            ? ReportStatus.Completed
            : ReportStatus.Failed;
        report.CompletedUtc = nowUtc;
        report.ModelName = outcome.ModelName;
        report.PromptVersion = outcome.PromptVersion;
        if (outcome.Completed)
        {
            report.ContentMarkdown = outcome.ContentMarkdown;
            report.CitationsJson = outcome.CitationsJson;
            report.FailureReason = null;
            report.ViolationsJson = null;
        }
        else
        {
            // Validator rejection fails closed: no content stored
            // as completed, reason + violations retained (decision 4).
            report.ContentMarkdown = null;
            report.CitationsJson = null;
            report.FailureReason = Truncate(outcome.FailureReason, 512)
                ?? "generation_failed";
            report.ViolationsJson = outcome.ViolationsJson;
        }

        foreach (var call in outcome.ToolCalls)
        {
            db.ReportToolCalls.Add(new ReportToolCall
            {
                Id = Guid.NewGuid(),
                OrganizationId = report.OrganizationId,
                ReportId = report.Id,
                Sequence = call.Sequence,
                ToolName = call.ToolName,
                ArgumentsJson = call.ArgumentsJson,
                ResultHash = ResultHash(call),
                RowCount = Math.Max(0, call.RowCount),
                LatencyMs = Math.Max(0, call.LatencyMs),
                Outcome = call.Outcome,
                CreatedUtc = nowUtc,
            });
        }

        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> RequeueAsync(Guid reportId, CancellationToken ct)
    {
        var updated = await db.Reports
            .Where(r => r.Id == reportId && r.Status == ReportStatus.Running)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(r => r.Status, ReportStatus.Queued)
                    .SetProperty(r => r.StartedUtc, (DateTime?)null),
                ct);
        SyncTracked(reportId, ReportStatus.Queued);
        return updated == 1;
    }

    public async Task<bool> FailAsync(
        Guid reportId, string failureReason, DateTime nowUtc,
        AuditEntry auditEntry, CancellationToken ct)
    {
        var report = await db.Reports
            .FirstOrDefaultAsync(r => r.Id == reportId, ct);
        if (report is null || report.Status != ReportStatus.Running)
        {
            return false;
        }

        report.Status = ReportStatus.Failed;
        report.FailureReason = Truncate(failureReason, 512);
        report.CompletedUtc = nowUtc;
        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private void SyncTracked(Guid reportId, ReportStatus status)
    {
        var tracked = db.ChangeTracker.Entries<Report>()
            .FirstOrDefault(e => e.Entity.Id == reportId)?.Entity;
        if (tracked is not null)
        {
            tracked.Status = status;
            tracked.StartedUtc = null;
        }
    }

    /// <summary>
    /// Tamper-evidence without storing payloads (design §3):
    /// SHA-256 over the canonical tool-call record.
    /// </summary>
    private static string ResultHash(AiToolCallLog call)
    {
        var canonical = string.Join(
            "|", call.Sequence, call.ToolName, call.ArgumentsJson,
            call.RowCount, call.Outcome);
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))
            .ToLowerInvariant();
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength
            ? value
            : value[..maxLength];

    private static IReadOnlyList<ReportCitationDto> ParseCitations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return document.RootElement.EnumerateArray()
                .Select(c => new ReportCitationDto(
                    c.TryGetProperty("toolCallId", out var id)
                        ? id.ToString()
                        : string.Empty,
                    c.TryGetProperty("toolName", out var name)
                        ? name.GetString() ?? string.Empty
                        : string.Empty))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<JsonElement> ParseViolations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray()
                    .Select(v => v.Clone()).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static JsonElement ParseJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var document = JsonDocument.Parse("{}");
            return document.RootElement.Clone();
        }
    }
}
