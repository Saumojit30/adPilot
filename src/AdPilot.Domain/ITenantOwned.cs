namespace AdPilot.Domain;

/// <summary>
/// Marker for entities that belong to exactly one organization (tenant).
/// Every ITenantOwned table gets SQL Server row-level security predicates
/// generated from the EF model (data-model.md, NFR-1, ADR-002), so a new
/// tenant table cannot be forgotten.
///
/// Deliberately NOT tenant-owned: Organization (it IS the tenant), AppUser
/// and RefreshToken (identity, pre-tenant), and Membership — the ERD in
/// data-model.md places memberships outside the tenant boundary, and RLS on
/// Membership would break login bootstrap (memberships must be readable to
/// discover which organizations a user belongs to, before any tenant context
/// exists). Membership still carries OrganizationId and composite foreign
/// keys; it is protected by user-scoped queries in the application layer.
/// </summary>
public interface ITenantOwned
{
    Guid OrganizationId { get; }
}
