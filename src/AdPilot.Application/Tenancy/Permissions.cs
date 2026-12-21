using AdPilot.Domain;

namespace AdPilot.Application.Tenancy;

/// <summary>
/// Permission constants + static role→permission map (architecture §3,
/// FR-1.5). T3 built minimal scaffolding (adaccounts.read only); T4
/// completes the matrix for every endpoint existing through T4
/// (design §2, matching the api-contract role column exactly:
/// Viewer &lt; Analyst &lt; Admin &lt; Owner, a role includes every role
/// to its left). Controllers declare a permission, never a role.
/// Future tasks add one constant + map entries + a matrix test row.
/// Analyst gains no T4 permission — its distinguishing permissions
/// arrive with T10/T13/T16.
/// </summary>
public static class Permissions
{
    public const string AdAccountsRead = "adaccounts.read";
    public const string AdAccountsWrite = "adaccounts.write";
    public const string AdAccountsSync = "adaccounts.sync";
    public const string OrganizationsCurrentRead = "organizations.current.read";
    public const string MembersRead = "members.read";
    public const string InvitationsManage = "invitations.manage";
    public const string MembersRoleChange = "members.role.change";
    public const string MembersRemove = "members.remove";
    public const string AuditRead = "audit.read";
    public const string AnalyticsRead = "analytics.read";
    public const string AnomaliesRead = "anomalies.read";
    public const string AnomaliesWrite = "anomalies.write";
    // T12: recommendations.read Analyst+ (mcp-design tool gate;
    // api-contract Viewer divergence recorded in T12 design §1).
    public const string RecommendationsRead = "recommendations.read";
    // T14: reports.read Viewer+ (list/detail/export),
    // reports.generate Analyst+ (queue + tool-call log) — contract
    // roles (design §5, decision 2).
    public const string ReportsRead = "reports.read";
    public const string ReportsGenerate = "reports.generate";
    // T16: simulations.read Viewer+ (baseline + what-if project),
    // simulations.save Analyst+ (save/accept/reject scenarios).
    public const string SimulationsRead = "simulations.read";
    public const string SimulationsSave = "simulations.save";

    /// <summary>Every permission, for policy registration and matrix tests.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        AdAccountsRead,
        AdAccountsWrite,
        AdAccountsSync,
        OrganizationsCurrentRead,
        MembersRead,
        InvitationsManage,
        MembersRoleChange,
        MembersRemove,
        AuditRead,
        AnalyticsRead,
        AnomaliesRead,
        AnomaliesWrite,
        RecommendationsRead,
        ReportsRead,
        ReportsGenerate,
        SimulationsRead,
        SimulationsSave,
    ];

    private static readonly IReadOnlyDictionary<Role, string[]> Map =
        new Dictionary<Role, string[]>
        {
            // T10: anomalies.read Viewer+, anomalies.write Analyst+
            // (catalogue V/A) — first Analyst != Viewer split.
            [Role.Viewer] =
                [AdAccountsRead, OrganizationsCurrentRead, AnalyticsRead, AnomaliesRead,
                 ReportsRead, SimulationsRead],
            [Role.Analyst] =
            [
                AdAccountsRead, OrganizationsCurrentRead, AnalyticsRead,
                AnomaliesRead, AnomaliesWrite, RecommendationsRead,
                ReportsRead, ReportsGenerate, SimulationsRead,
                SimulationsSave,
            ],
            // T5: adaccounts.write Admin+ (FR-2.1/US-2; Analyst 403).
            // T6: adaccounts.sync Admin+ (catalogue role D, decision 3).
            // T7: analytics.read Viewer+ (catalogue role V, FR-4).
            [Role.Admin] =
            [
                AdAccountsRead, AdAccountsWrite, AdAccountsSync,
                OrganizationsCurrentRead,
                MembersRead, InvitationsManage, AuditRead, AnalyticsRead,
                AnomaliesRead, AnomaliesWrite, RecommendationsRead,
                ReportsRead, ReportsGenerate, SimulationsRead,
                SimulationsSave,
            ],
            [Role.Owner] =
            [
                AdAccountsRead, AdAccountsWrite, AdAccountsSync,
                OrganizationsCurrentRead,
                MembersRead, InvitationsManage, AuditRead, AnalyticsRead,
                AnomaliesRead, AnomaliesWrite, RecommendationsRead,
                ReportsRead, ReportsGenerate, SimulationsRead,
                SimulationsSave, MembersRoleChange, MembersRemove,
            ],
        };

    /// <summary>
    /// Permissions granted to a role in the active organization, for the
    /// additive `permissions` array on auth/me responses (T8 decision 6:
    /// server map is the single source of truth for web nav; hiding in
    /// the UI is UX only, policies above remain the enforcement).
    /// Empty when there is no active organization.
    /// </summary>
    public static IReadOnlyList<string> ForRole(Role? role) =>
        role is not null && Map.TryGetValue(role.Value, out var granted)
            ? granted.ToList()
            : [];

    public static bool IsGranted(Role? role, string permission) =>
        role is not null
        && Map.TryGetValue(role.Value, out var granted)
        && granted.Contains(permission);
}
