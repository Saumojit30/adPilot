using AdPilot.Domain;

namespace AdPilot.Application.Tenancy;

/// <summary>
/// Permission constants + static role→permission map (architecture §3,
/// FR-1.5; T3 decision 3: minimal scaffolding — only permissions
/// existing endpoints need; T4 adds member/invitation/switch/audit).
/// Controllers declare a permission, never a role.
/// </summary>
public static class Permissions
{
    public const string AdAccountsRead = "adaccounts.read";

    private static readonly IReadOnlyDictionary<Role, string[]> Map =
        new Dictionary<Role, string[]>
        {
            [Role.Viewer] = [AdAccountsRead],
            [Role.Analyst] = [AdAccountsRead],
            [Role.Admin] = [AdAccountsRead],
            [Role.Owner] = [AdAccountsRead],
        };

    public static bool IsGranted(Role? role, string permission) =>
        role is not null
        && Map.TryGetValue(role.Value, out var granted)
        && granted.Contains(permission);
}
