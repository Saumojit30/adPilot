using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Application.Reports;

// T14 API use cases (FR-6.3–6.5, design §2/§5). Controllers declare
// reports.read / reports.generate; tenant and actor come only from
// the validated token via ITenantContext. Generation itself is the
// Worker's job (async queue, ADR-006) — POST only queues.

public sealed class QueueReport(
    ITenantContext tenant, IReportStore store, TimeProvider clock)
{
    public async Task<QueuedReportResponse> ExecuteAsync(
        string prompt, DateOnly from, DateOnly to,
        RequestAuditContext request, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var actorUserId = tenant.UserId
            ?? throw new InvalidOperationException(
                "Queueing a report requires an acting user.");
        var report = new Report
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            RequestedBy = actorUserId,
            Prompt = prompt,
            FromDate = from,
            ToDate = to,
            Status = ReportStatus.Queued,
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
        };
        // Audit detail: ids + range + prompt length only — never the
        // prompt text itself (design §5).
        var audit = AuditEntry.Create(
            organizationId, actorUserId, AuditActions.ReportRequested,
            report.Id.ToString(), request,
            ("from", from.ToString("yyyy-MM-dd")),
            ("to", to.ToString("yyyy-MM-dd")),
            ("promptLength", prompt.Length));
        await store.QueueAsync(report, audit, ct);
        return new QueuedReportResponse(report.Id, report.Status.ToString());
    }
}

public sealed class ListReports(ITenantContext tenant, IReportStore store)
{
    public async Task<PagedResponse<ReportListItemDto>> ExecuteAsync(
        ReportStatus? status, int page, int pageSize, CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var (items, total) = await store.ListAsync(status, page, pageSize, ct);
        return new PagedResponse<ReportListItemDto>(items, page, pageSize, total);
    }
}

public sealed class GetReport(ITenantContext tenant, IReportStore store)
{
    public async Task<IdentityResult<ReportDetailDto>> ExecuteAsync(
        Guid reportId, CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var detail = await store.FindDetailAsync(reportId, ct);
        return detail is null
            ? ReportErrors.NotFound<ReportDetailDto>()
            : IdentityResult<ReportDetailDto>.Success(detail);
    }
}

public sealed class ListReportToolCalls(ITenantContext tenant, IReportStore store)
{
    public async Task<IdentityResult<IReadOnlyList<ReportToolCallDto>>> ExecuteAsync(
        Guid reportId, CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var toolCalls = await store.ListToolCallsAsync(reportId, ct);
        return toolCalls is null
            ? ReportErrors.NotFound<IReadOnlyList<ReportToolCallDto>>()
            : IdentityResult<IReadOnlyList<ReportToolCallDto>>.Success(toolCalls);
    }
}

public sealed class ExportReport(ITenantContext tenant, IReportStore store)
{
    public async Task<IdentityResult<ReportExport>> ExecuteAsync(
        Guid reportId, CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var export = await store.FindExportAsync(reportId, ct);
        if (export is null)
        {
            return ReportErrors.NotFound<ReportExport>();
        }

        return export.Status == ReportStatus.Completed
            ? IdentityResult<ReportExport>.Success(export)
            : IdentityResult<ReportExport>.Failure(
                409, "report.not_completed",
                "Only a completed report can be exported.");
    }
}

internal static class ReportErrors
{
    /// <summary>Identical 404 for nonexistent and cross-tenant ids.</summary>
    public static IdentityResult<T> NotFound<T>() =>
        IdentityResult<T>.Failure(
            404, "resource.not_found", "Report not found.");
}
