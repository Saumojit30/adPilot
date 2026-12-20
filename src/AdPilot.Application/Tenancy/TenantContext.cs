using AdPilot.Domain;

namespace AdPilot.Application.Tenancy;

/// <summary>
/// The active tenant for the current flow (T3 design §1, NFR-1).
/// Populated ONLY from validated JWT claims per request (Api tenant
/// middleware) or from an explicit <see cref="ITenantScope"/> begun by
/// background/bootstrap code. Nothing reads a tenant from a request
/// body, query string, route or header — architecture tests enforce it.
/// </summary>
public interface ITenantContext
{
    /// <summary>Active organization, or null when there is no tenant.</summary>
    Guid? OrganizationId { get; }

    /// <summary>Acting user, or null for anonymous/job flows.</summary>
    Guid? UserId { get; }

    /// <summary>Role in the active organization; null when no org (T2 rule).</summary>
    Role? Role { get; }

    bool HasTenant => OrganizationId is not null;

    /// <summary>Returns the organization id or throws TenantContextMissing.</summary>
    Guid RequireOrganizationId();
}

/// <summary>
/// Begins an ambient tenant scope. The owning flow must dispose it;
/// disposal restores the previous state (nesting supported), and after
/// the outermost dispose the context is empty — fail-closed.
/// </summary>
public interface ITenantScope
{
    IDisposable BeginOrganization(
        Guid organizationId, Guid? userId = null, Role? role = null);

    /// <summary>User-only scope for ADR-009 bootstrap reads.</summary>
    IDisposable BeginUser(Guid userId);
}

/// <summary>Immutable ambient tenant state.</summary>
public sealed record TenantState(Guid? OrganizationId, Guid? UserId, Role? Role)
{
    public static readonly TenantState Empty = new(null, null, null);
}

/// <summary>
/// AsyncLocal ambient implementation (BCL only — Application knows
/// nothing of HTTP/SQL). Registered as a singleton accessor; both
/// interfaces resolve to this one instance so consumers can never
/// disagree. AsyncLocal flows into awaited children; mutations inside
/// a child do not flow back up, which is why Begin* returns a
/// disposable the owning flow disposes. Parallel multi-tenant fan-out
/// over one DbContext is a forbidden pattern (design §1).
/// </summary>
public sealed class AmbientTenantContext : ITenantContext, ITenantScope
{
    private readonly AsyncLocal<TenantState?> _current = new();

    public Guid? OrganizationId => _current.Value?.OrganizationId;

    public Guid? UserId => _current.Value?.UserId;

    public Role? Role => _current.Value?.Role;

    public bool HasTenant => OrganizationId is not null;

    public Guid RequireOrganizationId() =>
        OrganizationId ?? throw new TenantContextMissingException();

    public IDisposable BeginOrganization(
        Guid organizationId, Guid? userId = null, Role? role = null) =>
        Begin(new TenantState(organizationId, userId, role));

    public IDisposable BeginUser(Guid userId) =>
        Begin(new TenantState(null, userId, null));

    /// <summary>
    /// Begins a scope from already-validated claim values (Api tenant
    /// middleware). Unparseable values are the caller's responsibility
    /// to fail closed before calling this.
    /// </summary>
    public IDisposable Begin(TenantState state)
    {
        var previous = _current.Value;
        _current.Value = state;
        return new Scope(this, previous);
    }

    private sealed class Scope(AmbientTenantContext owner, TenantState? previous)
        : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner._current.Value = previous;
        }
    }
}

/// <summary>
/// A tenant operation was attempted with no organization context.
/// Fail-closed: jobs/bootstrap must establish a scope first. Stable
/// code for problem-details mapping; indicates a bug, not a client
/// error (design §4).
/// </summary>
public sealed class TenantContextMissingException()
    : InvalidOperationException(
        "No tenant (organization) context is established for this operation.")
{
    public string Code => "tenant.context_missing";
}

/// <summary>
/// A write tried to touch another tenant's row (preset OrganizationId
/// differs from context, or an update tried to move a row between
/// tenants). Thrown before any SQL runs (design §4).
/// </summary>
public sealed class TenantMismatchException(string message)
    : InvalidOperationException(message)
{
    public string Code => "tenant.mismatch";
}
