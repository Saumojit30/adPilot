using AdPilot.Domain;

namespace AdPilot.Application.AdAccounts;

/// <summary>
/// Read shape for a connected ad account (FR-2.4 connection health).
/// EncryptedCredential is never selected into this DTO (FR-2.1).
/// </summary>
public sealed record AdAccountDto(
    Guid Id,
    string Channel,
    string ExternalAccountId,
    string DisplayName,
    string Currency,
    string Status,
    DateTime? LastSyncUtc,
    string? LastError);

/// <summary>
/// Tenant-scoped ad-account reads. Implementations query under the EF
/// global filter with no explicit organization predicate — the point
/// of T3 is proving the plumbing (design §7). The tenant comes only
/// from ITenantContext, never from a parameter.
/// </summary>
public interface IAdAccountStore
{
    Task<IReadOnlyList<AdAccountDto>> ListAsync(CancellationToken ct);

    /// <summary>Null when the id is nonexistent OR another tenant's.</summary>
    Task<AdAccountDto?> FindByIdAsync(Guid id, CancellationToken ct);
}

public sealed class ListAdAccounts(IAdAccountStore store)
{
    public Task<IReadOnlyList<AdAccountDto>> ExecuteAsync(CancellationToken ct) =>
        store.ListAsync(ct);
}

public sealed class GetAdAccount(IAdAccountStore store)
{
    public Task<AdAccountDto?> ExecuteAsync(Guid id, CancellationToken ct) =>
        store.FindByIdAsync(id, ct);
}

/// <summary>Entity → DTO mapping, shared by store implementations.</summary>
public static class AdAccountMapping
{
    public static AdAccountDto ToDto(AdAccount account) => new(
        account.Id,
        account.Channel.ToString().ToLowerInvariant(),
        account.ExternalAccountId,
        account.DisplayName,
        account.Currency,
        account.Status.ToString(),
        account.LastSyncUtc,
        account.LastError);
}
