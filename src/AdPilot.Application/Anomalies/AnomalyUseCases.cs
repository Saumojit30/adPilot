using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;

namespace AdPilot.Application.Anomalies;

// T10 lifecycle use cases (FR-5.2/5.3, design §6). Controllers
// declare anomalies.read/write; tenant and actor come only from the
// validated token via ITenantContext.

public sealed class ListAnomalies(
    ITenantContext tenant, IAnomalyStore store, TimeProvider clock)
{
    public async Task<PagedResponse<AnomalyDto>> ExecuteAsync(
        AnomalyListQuery query, CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var (items, total) = await store.ListAsync(
            query, clock.GetUtcNow().UtcDateTime, ct);
        return new PagedResponse<AnomalyDto>(
            items, query.Page, query.PageSize, total);
    }
}

public sealed class AcknowledgeAnomaly(
    ITenantContext tenant, IAnomalyStore store, TimeProvider clock)
{
    public Task<IdentityResult<AnomalyDto>> ExecuteAsync(
        Guid anomalyId, RequestAuditContext request, CancellationToken ct) =>
        AnomalyTransition.ExecuteAsync(
            tenant, store, clock, anomalyId, AnomalyStatus.Acknowledged,
            snoozedUntilUtc: null, AuditActions.AnomalyAcknowledged,
            request, ct);
}

public sealed class SnoozeAnomaly(
    ITenantContext tenant, IAnomalyStore store, TimeProvider clock)
{
    public Task<IdentityResult<AnomalyDto>> ExecuteAsync(
        Guid anomalyId, DateTime snoozeUntilUtc,
        RequestAuditContext request, CancellationToken ct) =>
        AnomalyTransition.ExecuteAsync(
            tenant, store, clock, anomalyId, AnomalyStatus.Snoozed,
            snoozeUntilUtc, AuditActions.AnomalySnoozed, request, ct);
}

public sealed class DismissAnomaly(
    ITenantContext tenant, IAnomalyStore store, TimeProvider clock)
{
    public Task<IdentityResult<AnomalyDto>> ExecuteAsync(
        Guid anomalyId, RequestAuditContext request, CancellationToken ct) =>
        AnomalyTransition.ExecuteAsync(
            tenant, store, clock, anomalyId, AnomalyStatus.Dismissed,
            snoozedUntilUtc: null, AuditActions.AnomalyDismissed,
            request, ct);
}

internal static class AnomalyTransition
{
    public static async Task<IdentityResult<AnomalyDto>> ExecuteAsync(
        ITenantContext tenant,
        IAnomalyStore store,
        TimeProvider clock,
        Guid anomalyId,
        AnomalyStatus target,
        DateTime? snoozedUntilUtc,
        string auditAction,
        RequestAuditContext request,
        CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var actorUserId = tenant.UserId
            ?? throw new InvalidOperationException(
                "Anomaly lifecycle requires an acting user.");
        var audit = AuditEntry.Create(
            organizationId, actorUserId, auditAction,
            anomalyId.ToString(), request,
            ("status", target.ToString()),
            ("snoozedUntilUtc",
                snoozedUntilUtc?.ToString("O",
                    System.Globalization.CultureInfo.InvariantCulture)));
        var (outcome, anomaly) = await store.TransitionAsync(
            anomalyId, target, snoozedUntilUtc, actorUserId,
            clock.GetUtcNow().UtcDateTime, audit, ct);
        return outcome switch
        {
            AnomalyMutationOutcome.Done => IdentityResult<AnomalyDto>.Success(anomaly!),
            AnomalyMutationOutcome.AlreadyDismissed =>
                IdentityResult<AnomalyDto>.Failure(
                    409, "anomaly.already_dismissed",
                    "This alert has been dismissed and cannot change state."),
            _ => IdentityResult<AnomalyDto>.Failure(
                404, "resource.not_found", "Anomaly not found."),
        };
    }
}
