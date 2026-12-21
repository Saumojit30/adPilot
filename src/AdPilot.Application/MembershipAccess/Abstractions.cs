using System.Text.Json;
using AdPilot.Domain;

namespace AdPilot.Application.MembershipAccess;

// T4 membership-access abstractions (FR-1.3–FR-1.6): audit writer,
// invitation delivery seam, and the store behind invitations/members/
// audit reads. Use cases orchestrate; Infrastructure implements over
// the ambient DbContext so mutation + audit share one transaction
// (decision 4: fail-closed, never best-effort).

/// <summary>Audit action vocabulary (design §6). Two reserved for T5/T12.</summary>
public static class AuditActions
{
    public const string InvitationCreated = "invitation.created";
    public const string InvitationResent = "invitation.resent";
    public const string InvitationRevoked = "invitation.revoked";
    public const string InvitationAccepted = "invitation.accepted";
    public const string InvitationAcceptDenied = "invitation.accept_denied";
    public const string MemberRoleChanged = "member.role_changed";
    public const string MemberRemoved = "member.removed";
    public const string OrganizationSwitched = "organization.switched";
    public const string OrganizationSwitchDenied = "organization.switch_denied";
    public const string LoginSucceeded = "auth.login_succeeded";

    // adaccount.connected reserved in T4, written from T5 (FR-1.6).
    public const string AdAccountConnected = "adaccount.connected";
    public const string AdAccountDisconnected = "adaccount.disconnected";

    // T6 sync lifecycle (FR-3.1/FR-3.5): requested actor is the caller
    // or system (scheduled); succeeded/failed actor is system.
    public const string AdAccountSyncRequested = "adaccount.sync_requested";
    public const string AdAccountSyncSucceeded = "adaccount.sync_succeeded";
    public const string AdAccountSyncFailed = "adaccount.sync_failed";
    public const string ReportToolCalled = "report.tool_called";
    // T12: denied MCP tool calls (permission/rate/unknown tool).
    public const string ReportToolDenied = "report.tool_denied";

    // T14 report lifecycle bookends (design §5): requested actor is
    // the caller; completed/failed actor is system with the
    // requester id in detail. Never prompt/content/token in detail.
    public const string ReportRequested = "report.requested";
    public const string ReportCompleted = "report.completed";
    public const string ReportFailed = "report.failed";

    // T10 anomaly lifecycle (FR-5.2/5.3): detected/auto_resolved actor
    // is system (null); acknowledged/snoozed/dismissed actor is caller.
    public const string AnomalyDetected = "anomaly.detected";
    public const string AnomalyAutoResolved = "anomaly.auto_resolved";
    public const string AnomalyAcknowledged = "anomaly.acknowledged";
    public const string AnomalySnoozed = "anomaly.snoozed";
    public const string AnomalyDismissed = "anomaly.dismissed";

    // T16 saved-scenario lifecycle: actor is the caller; detail
    // carries ids/window/total/mode/status only, never allocations
    // or projected figures. Baseline/project write no audit rows.
    public const string SimulationScenarioSaved = "simulation.scenario_saved";
    public const string SimulationScenarioAccepted = "simulation.scenario_accepted";
    public const string SimulationScenarioRejected = "simulation.scenario_rejected";
}

/// <summary>Per-request facts an audit row carries (correlation id, IP).</summary>
public sealed record RequestAuditContext(string? CorrelationId, string? IpAddress)
{
    public static readonly RequestAuditContext None = new(null, null);
}

/// <summary>
/// One audit row to write. Detail holds small structured facts only —
/// never tokens, passwords or raw invite links (design §6).
/// </summary>
public sealed record AuditEntry(
    Guid OrganizationId,
    Guid? ActorUserId,
    string Action,
    string Target,
    IReadOnlyDictionary<string, object?>? Detail,
    string? CorrelationId)
{
    public string? ToDetailJson() =>
        Detail is null || Detail.Count == 0
            ? null
            : JsonSerializer.Serialize(Detail);

    /// <summary>Builds an entry, folding the request IP into Detail.</summary>
    public static AuditEntry Create(
        Guid organizationId,
        Guid? actorUserId,
        string action,
        string target,
        RequestAuditContext request,
        params (string Key, object? Value)[] detail)
    {
        var facts = new Dictionary<string, object?>();
        foreach (var (key, value) in detail)
        {
            facts[key] = value;
        }

        if (request.IpAddress is not null)
        {
            facts["ip"] = request.IpAddress;
        }

        return new AuditEntry(
            organizationId, actorUserId, action, target, facts, request.CorrelationId);
    }
}

/// <summary>
/// The single audit write door (design §6, scan-enforced). Stage adds
/// the row to the ambient unit of work without saving, so the caller's
/// mutation SaveChanges commits both or neither (decision 4). WriteAsync
/// stages and saves immediately (denied-switch audit, where the audit
/// row is the only write).
/// </summary>
public interface IAuditWriter
{
    /// <summary>Stages a row; returns a handle for Unstage on caller failure.</summary>
    object Stage(AuditEntry entry);

    /// <summary>Removes a staged row that must not be flushed.</summary>
    void Unstage(object staged);

    Task WriteAsync(AuditEntry entry, CancellationToken ct);
}

/// <summary>What the delivery seam receives; raw token exists only here.</summary>
public sealed record InvitationDeliveryMessage(
    Guid InvitationId,
    Guid OrganizationId,
    string Email,
    Role Role,
    string RawToken,
    DateTime ExpiresUtc);

/// <summary>
/// Invitation delivery seam (decision 1). V1 implementation returns the
/// accept link to the inviting Admin (delivery stubbed per data-model)
/// and never logs the token; a real mailer replaces the implementation,
/// not the call sites. Returns the accept URL when the seam surfaces
/// one to the inviter, else null.
/// </summary>
public interface IInvitationDelivery
{
    Task<string?> DeliverAsync(InvitationDeliveryMessage message, CancellationToken ct);
}

/// <summary>One member row as member management needs it.</summary>
public sealed record MemberInfo(
    Guid UserId, string Email, string DisplayName, Role Role);

public enum InvitationMutationOutcome
{
    Done,
    NotFound,
    AlreadyAccepted,
    AlreadyRevoked,
}

public enum MemberMutationOutcome
{
    Done,
    NoOp,
    NotFound,
    LastOwner,
}

/// <summary>
/// Invitation/member/audit persistence under the ambient tenant context.
/// Mutating methods take the audit entry and stage it inside the same
/// transaction as the mutation (decision 4); the ambient organization
/// must be the target organization before the call (session-context
/// ordering, T3 design §5).
/// </summary>
public interface IMembershipAccessStore
{
    Task<bool> IsMemberByEmailAsync(
        Guid organizationId, string normalizedEmail, CancellationToken ct);

    Task<bool> PendingInvitationExistsAsync(
        Guid organizationId, string normalizedEmail, CancellationToken ct);

    /// <summary>
    /// Inserts invitation + token index + staged audit in one save.
    /// False when the filtered unique pending index rejects a race.
    /// </summary>
    Task<bool> CreateInvitationAsync(
        Invitation invitation,
        InvitationTokenIndex index,
        AuditEntry audit,
        CancellationToken ct);

    Task<IReadOnlyList<Invitation>> ListPendingInvitationsAsync(
        Guid organizationId, CancellationToken ct);

    /// <summary>Rotates token hash + index row and resets expiry, with audit.</summary>
    Task<(InvitationMutationOutcome Outcome, Invitation? Invitation)>
        ResendInvitationAsync(
            Guid organizationId,
            Guid invitationId,
            string newTokenHash,
            DateTime newExpiresUtc,
            AuditEntry audit,
            CancellationToken ct);

    /// <summary>Sets RevokedUtc and deletes the index row, with audit.</summary>
    Task<(InvitationMutationOutcome Outcome, Invitation? Invitation)>
        RevokeInvitationAsync(
            Guid organizationId,
            Guid invitationId,
            DateTime nowUtc,
            AuditEntry audit,
            CancellationToken ct);

    Task<IReadOnlyList<MemberInfo>> ListMembersAsync(
        Guid organizationId, CancellationToken ct);

    /// <summary>
    /// Role change with last-Owner protection checked inside the
    /// transaction. NoOp (same role) writes no audit row (design §5).
    /// Audit detail is completed by the store with old/new role.
    /// </summary>
    Task<MemberMutationOutcome> ChangeMemberRoleAsync(
        Guid organizationId,
        Guid targetUserId,
        Role newRole,
        AuditEntry audit,
        CancellationToken ct);

    /// <summary>
    /// Removal with last-Owner protection; also revokes every refresh
    /// chain of the target user in the same transaction (design §5).
    /// </summary>
    Task<MemberMutationOutcome> RemoveMemberAsync(
        Guid organizationId,
        Guid targetUserId,
        DateTime nowUtc,
        AuditEntry audit,
        CancellationToken ct);

    Task<Organization?> GetOrganizationAsync(Guid organizationId, CancellationToken ct);

    Task<(IReadOnlyList<AuditLog> Items, int Total)> ListAuditLogsAsync(
        Guid organizationId,
        string? action,
        Guid? actorUserId,
        DateTime? fromUtc,
        DateTime? toUtc,
        int page,
        int pageSize,
        CancellationToken ct);
}
