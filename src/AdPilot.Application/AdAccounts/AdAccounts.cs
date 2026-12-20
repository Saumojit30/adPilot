using AdPilot.Application.Analytics;
using AdPilot.Application.Connectors;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using FluentValidation;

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

    /// <summary>Existing account for the external id in this tenant.</summary>
    Task<AdAccount?> FindByExternalAsync(
        Channel channel, string externalAccountId, CancellationToken ct);

    /// <summary>
    /// Inserts account + staged audit in one save. False when
    /// UX_AdAccount_External rejects a concurrent duplicate.
    /// </summary>
    Task<bool> CreateAsync(
        AdAccount account, AuditEntry audit, CancellationToken ct);

    /// <summary>Reconnect/rotation: replace credential, back to Connected.</summary>
    Task ReconnectAsync(
        Guid id, string encryptedCredential, string displayName,
        string currency, AuditEntry audit, CancellationToken ct);

    /// <summary>
    /// Disconnect wipes the credential (data kept); purge hard-deletes
    /// account + children. Audit staged in the same transaction.
    /// </summary>
    Task<DisconnectOutcome> DisconnectAsync(
        Guid id, bool purge, AuditEntry audit, CancellationToken ct);
}

public enum DisconnectOutcome
{
    Done,
    NotFound,
    AlreadyDisconnected,
}

/// <summary>Connect request (FR-2.1); tenant never in body (T3).</summary>
public sealed record ConnectAdAccountRequest(
    string? Channel, string? ExternalAccountId, string? Credential,
    string? DisplayName);

public sealed class ConnectAdAccountRequestValidator
    : AbstractValidator<ConnectAdAccountRequest>
{
    public ConnectAdAccountRequestValidator()
    {
        RuleFor(r => r.Channel)
            .NotEmpty().WithMessage("Channel is required.")
            .Must(value => ChannelParsing.TryParse(value, out _))
            .WithMessage("Channel must be Google, Meta or Amazon.");
        RuleFor(r => r.ExternalAccountId)
            .NotEmpty().WithMessage("External account id is required.")
            .MaximumLength(128);
        RuleFor(r => r.Credential)
            .NotEmpty().WithMessage("Credential is required.")
            .MaximumLength(4096);
        RuleFor(r => r.DisplayName).MaximumLength(200);
    }
}

public static class ChannelParsing
{
    public static bool TryParse(string? value, out Channel channel) =>
        Enum.TryParse(value, ignoreCase: true, out channel)
        && Enum.IsDefined(channel);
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

/// <summary>
/// Connect an ad account (FR-2.1, US-2, design §5): validate the
/// credential through connector discovery, encrypt at rest bound to
/// the row, audit same-transaction. Duplicate Connected -> 409;
/// reconnecting a Disconnected/Error account rotates the credential.
/// The credential never appears in the response, audit detail or logs.
/// </summary>
public sealed class ConnectAdAccount(
    ITenantContext tenant,
    IAdAccountStore store,
    IChannelConnectorFactory connectors,
    ICredentialProtector protector,
    IAnalyticsCacheInvalidator cacheInvalidator)
{
    public async Task<IdentityResult<AdAccountDto>> ExecuteAsync(
        ConnectAdAccountRequest request, RequestAuditContext audit,
        CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        ChannelParsing.TryParse(request.Channel, out var channel);
        var externalAccountId = request.ExternalAccountId!.Trim();
        var connector = connectors.For(channel);

        ChannelAccount discovered;
        try
        {
            var accounts = await connector.ListAccountsAsync(
                new ChannelCredential(request.Credential!), ct);
            var match = accounts.FirstOrDefault(a =>
                string.Equals(
                    a.ExternalAccountId, externalAccountId,
                    StringComparison.Ordinal));
            if (match is null)
            {
                return CredentialRejected();
            }

            discovered = match;
        }
        catch (ConnectorAuthException)
        {
            return CredentialRejected();
        }
        catch (ConnectorException)
        {
            return IdentityResult<AdAccountDto>.Failure(
                502, "adaccount.connector_unavailable",
                "The ad platform could not validate the credential.");
        }

        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? discovered.DisplayName
            : request.DisplayName.Trim();
        var encrypted = protector.Protect(
            request.Credential!, organizationId, channel, externalAccountId);

        var existing = await store.FindByExternalAsync(
            channel, externalAccountId, ct);
        if (existing is not null)
        {
            if (existing.Status == AdAccountStatus.Connected)
            {
                return IdentityResult<AdAccountDto>.Failure(
                    409, "adaccount.already_connected",
                    "This ad account is already connected.");
            }

            // Reconnect/rotation path (design §5).
            var reconnectAudit = AuditEntry.Create(
                organizationId, tenant.UserId,
                AuditActions.AdAccountConnected, existing.Id.ToString(),
                audit,
                ("channel", channel.ToString()),
                ("externalAccountId", externalAccountId),
                ("reconnected", true));
            await store.ReconnectAsync(
                existing.Id, encrypted, displayName, discovered.Currency,
                reconnectAudit, ct);
            // Account set changed: cached aggregates are stale (T7 §6).
            await cacheInvalidator.InvalidateAsync(organizationId, ct);
            var reconnected = await store.FindByIdAsync(existing.Id, ct);
            return IdentityResult<AdAccountDto>.Success(reconnected!, status: 201);
        }

        var account = new AdAccount
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            Channel = channel,
            ExternalAccountId = externalAccountId,
            DisplayName = displayName,
            Currency = discovered.Currency,
            EncryptedCredential = encrypted,
            Status = AdAccountStatus.Connected,
            // Null until T6 actually syncs — never faked (design §5).
            LastSyncUtc = null,
            LastError = null,
        };
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.AdAccountConnected,
            account.Id.ToString(), audit,
            ("channel", channel.ToString()),
            ("externalAccountId", externalAccountId),
            ("reconnected", false));
        if (!await store.CreateAsync(account, auditEntry, ct))
        {
            return IdentityResult<AdAccountDto>.Failure(
                409, "adaccount.already_connected",
                "This ad account is already connected.");
        }

        await cacheInvalidator.InvalidateAsync(organizationId, ct);
        return IdentityResult<AdAccountDto>.Success(
            AdAccountMapping.ToDto(account), status: 201);
    }

    private static IdentityResult<AdAccountDto> CredentialRejected() =>
        IdentityResult<AdAccountDto>.Failure(
            400, "adaccount.credential_rejected",
            "The ad platform rejected the credential for this account.");
}

/// <summary>
/// Disconnect (FR-2.1, design §5): wipes the stored credential, data
/// kept; purge=true hard-deletes with children. Cross-tenant id is
/// the identical 404; already-disconnected without purge is 409.
/// </summary>
public sealed class DisconnectAdAccount(
    ITenantContext tenant, IAdAccountStore store,
    IAnalyticsCacheInvalidator cacheInvalidator)
{
    public async Task<IdentityResult<bool>> ExecuteAsync(
        Guid id, bool purge, RequestAuditContext audit, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var auditEntry = AuditEntry.Create(
            organizationId, tenant.UserId, AuditActions.AdAccountDisconnected,
            id.ToString(), audit, ("purged", purge));
        var outcome = await store.DisconnectAsync(id, purge, auditEntry, ct);
        if (outcome == DisconnectOutcome.Done)
        {
            // Disconnect/purge changes channel rows (T7 §6).
            await cacheInvalidator.InvalidateAsync(organizationId, ct);
        }

        return outcome switch
        {
            DisconnectOutcome.Done => IdentityResult<bool>.Success(true),
            DisconnectOutcome.AlreadyDisconnected =>
                IdentityResult<bool>.Failure(
                    409, "adaccount.already_disconnected",
                    "This ad account is already disconnected."),
            _ => IdentityResult<bool>.Failure(
                404, "resource.not_found", "Ad account not found."),
        };
    }
}
