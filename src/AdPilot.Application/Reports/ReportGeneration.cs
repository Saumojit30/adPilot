using AdPilot.Application.Mcp;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AdPilot.Application.Reports;

// T14 generation execution (design §3): the Worker claims Queued
// reports per-org, mints the 10-minute report token at claim time
// with the requester's CURRENT role, calls the ai-service (sole
// client), and persists the outcome atomically. The user JWT is
// never forwarded; the report token exists only in memory and in
// the /generate request body — never in logs, audit, or responses.

public enum ReportGenerationOutcome
{
    Completed,
    Failed,
    Requeued,
    Skipped,
}

/// <summary>
/// Executes one claimed report inside the ambient per-org scope.
/// Ordinary failures are recorded on the report row; only
/// infrastructure escapes (DB down) propagate to the scheduler's
/// isolation, leaving the report Running for stale reclaim.
/// </summary>
public sealed class ReportGenerator(
    IReportStore store,
    IReportTokenService tokens,
    IAiReportClient aiClient,
    ReportOptions options,
    TimeProvider clock,
    ILogger<ReportGenerator>? logger = null)
{
    public async Task<ReportGenerationOutcome> ExecuteAsync(
        Guid organizationId, Guid reportId, CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        if (!await store.ClaimAsync(reportId, nowUtc, ct))
        {
            // Lost the claim race or no longer Queued — exactly one
            // winner executes (design §3).
            return ReportGenerationOutcome.Skipped;
        }

        var report = await store.FindReportAsync(reportId, ct)
            ?? throw new InvalidOperationException(
                "Claimed report vanished before execution.");

        // Role re-validated at claim: a removed requester fails
        // closed without minting; a demoted requester mints with the
        // current role, never the stale queue-time role (design §3).
        var role = await store.FindMembershipRoleAsync(report.RequestedBy, ct);
        if (role is null)
        {
            await store.FailAsync(
                reportId, "requester_no_longer_member",
                clock.GetUtcNow().UtcDateTime,
                LifecycleAudit(
                    organizationId, report, AuditActions.ReportFailed,
                    ("failureReason", "requester_no_longer_member")),
                ct);
            return ReportGenerationOutcome.Failed;
        }

        var token = tokens.Mint(
            report.RequestedBy, organizationId, role.Value, reportId);
        AiGenerateOutcome outcome;
        try
        {
            outcome = await aiClient.GenerateAsync(
                new AiGenerateRequest(
                    reportId, report.Prompt, report.FromDate, report.ToDate,
                    token, reportId.ToString()),
                ct);
        }
        catch (AiServiceUnavailableException ex)
        {
            // Retryable transport failure: requeue within the attempt
            // bound, then terminal Failed. The exception message is
            // transport facts only — never token/prompt/content.
            logger?.LogWarning(
                "Report {ReportId} attempt {Attempts} transport failure: {Error}",
                reportId, report.Attempts, ex.Message);
            if (report.Attempts >= options.MaxAttempts)
            {
                await store.FailAsync(
                    reportId, "ai_service_unavailable",
                    clock.GetUtcNow().UtcDateTime,
                    LifecycleAudit(
                        organizationId, report, AuditActions.ReportFailed,
                        ("failureReason", "ai_service_unavailable"),
                        ("attempts", report.Attempts)),
                    ct);
                return ReportGenerationOutcome.Failed;
            }

            await store.RequeueAsync(reportId, ct);
            return ReportGenerationOutcome.Requeued;
        }

        // A 200 envelope is terminal either way: validator verdicts
        // are not retried (design §3). Content/citations persist
        // verbatim; failed content is withheld by the store.
        var audit = LifecycleAudit(
            organizationId, report,
            outcome.Completed
                ? AuditActions.ReportCompleted
                : AuditActions.ReportFailed,
            ("status", outcome.Completed ? "Completed" : "Failed"),
            ("modelName", outcome.ModelName),
            ("promptVersion", outcome.PromptVersion),
            ("toolCalls", outcome.ToolCalls.Count),
            ("failureReason", outcome.FailureReason));
        var persisted = await store.PersistOutcomeAsync(
            reportId, outcome, clock.GetUtcNow().UtcDateTime, audit, ct);
        return persisted
            ? outcome.Completed
                ? ReportGenerationOutcome.Completed
                : ReportGenerationOutcome.Failed
            : ReportGenerationOutcome.Skipped;
    }

    private static AuditEntry LifecycleAudit(
        Guid organizationId, Report report, string action,
        params (string Key, object? Value)[] detail)
    {
        // System actor; requester id in detail (design §5). Detail
        // carries ids/status/model only — never prompt/content/token.
        var facts = new List<(string, object?)>
        {
            ("requestedBy", report.RequestedBy.ToString()),
        };
        facts.AddRange(detail.Where(d => d.Value is not null));
        return AuditEntry.Create(
            organizationId, null, action, report.Id.ToString(),
            RequestAuditContext.None, facts.ToArray());
    }
}

/// <summary>One generation tick's counts, for logging/tests.</summary>
public sealed record ReportTickReport(
    int Organizations, int Completed, int Failed, int Requeued,
    int Reclaimed, int Skipped);

/// <summary>
/// T14 queue tick (design §3): loops organizations with per-org
/// tenant scope + fresh DI scope (T3/T6 job shape), reclaims stale
/// Running reports, executes queued reports sequentially. One
/// report/org failure never blocks the rest — and never silently.
/// The Worker host owns the timer; this class is one tick.
/// </summary>
public sealed class ReportGenerationScheduler(
    IServiceScopeFactory scopeFactory,
    ITenantScope tenantScope,
    ReportOptions options,
    TimeProvider clock,
    ILogger<ReportGenerationScheduler>? logger = null)
{
    public async Task<ReportTickReport> RunTickAsync(CancellationToken ct)
    {
        IReadOnlyList<Guid> organizationIds;
        using (var scope = scopeFactory.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IReportStore>();
            organizationIds = await store.ListOrganizationIdsAsync(ct);
        }

        var completed = 0;
        var failed = 0;
        var requeued = 0;
        var reclaimed = 0;
        var skipped = 0;

        foreach (var organizationId in organizationIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var tenant = tenantScope.BeginOrganization(organizationId);
                using var scope = scopeFactory.CreateScope();
                var services = scope.ServiceProvider;
                var store = services.GetRequiredService<IReportStore>();
                var generator = services.GetRequiredService<ReportGenerator>();
                var nowUtc = clock.GetUtcNow().UtcDateTime;

                var (reclaimRequeued, reclaimFailed) =
                    await store.ReclaimStaleAsync(
                        nowUtc, options.StaleRunningTimeout,
                        options.MaxAttempts, ct);
                reclaimed += reclaimRequeued + reclaimFailed;
                failed += reclaimFailed;

                foreach (var reportId in await store.ListQueuedReportIdsAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        switch (await generator.ExecuteAsync(
                                    organizationId, reportId, ct))
                        {
                            case ReportGenerationOutcome.Completed:
                                completed++;
                                break;
                            case ReportGenerationOutcome.Failed:
                                failed++;
                                break;
                            case ReportGenerationOutcome.Requeued:
                                requeued++;
                                break;
                            case ReportGenerationOutcome.Skipped:
                                skipped++;
                                break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Infrastructure escape: isolate it, log with
                        // ids, leave the report for stale reclaim.
                        logger?.LogError(
                            ex,
                            "Report {ReportId} generation escaped for " +
                            "organization {OrganizationId}.",
                            reportId, organizationId);
                        failed++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogError(
                    ex,
                    "Report tick failed for organization {OrganizationId}.",
                    organizationId);
                failed++;
            }
        }

        return new ReportTickReport(
            organizationIds.Count, completed, failed, requeued,
            reclaimed, skipped);
    }
}
