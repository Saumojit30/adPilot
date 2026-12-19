namespace AdPilot.Domain;

/// <summary>
/// Marker for entities that belong to exactly one organization (tenant).
/// Every ITenantOwned table gets SQL Server row-level security predicates
/// generated from the EF model (data-model.md, NFR-1, ADR-002), so a new
/// tenant table cannot be forgotten.
///
/// Deliberately NOT tenant-owned: Organization (it IS the tenant) and
/// AppUser / RefreshToken (identity, pre-tenant). Membership is the one
/// bridge case — see <see cref="IBridgeTenantOwned"/>.
/// </summary>
public interface ITenantOwned
{
    Guid OrganizationId { get; }
}

/// <summary>
/// Marker for bridge entities that belong to both a user and an
/// organization (today: Membership only). These get dual-predicate RLS
/// (ADR-009):
///
/// - FILTER (reads): a row is visible when its OrganizationId matches the
///   session OrganizationId context OR its UserId matches the session
///   UserId context. Login bootstrap sets only the UserId context (after
///   password verification), so a user sees exactly their own memberships
///   across organizations before any tenant context exists; normal
///   requests set both contexts.
/// - BLOCK (insert/update): organization context only. The UserId context
///   alone must never permit a write — otherwise a user could insert
///   themselves into another organization as Owner. Bootstrap writes
///   (creating an organization, whose GUID the app generates; accepting
///   an invitation, after token validation) must set the OrganizationId
///   session context server-side before writing (T2/T3 responsibility).
///
/// With neither context set, no rows are visible and writes are blocked.
/// </summary>
public interface IBridgeTenantOwned : ITenantOwned
{
    Guid UserId { get; }
}
