using AdPilot.Application.MembershipAccess;
using Microsoft.Extensions.Logging;

namespace AdPilot.Infrastructure.MembershipAccess;

/// <summary>
/// V1 invitation delivery (decision 1): email delivery is stubbed, so
/// the accept link is returned to the inviting Admin in the create/
/// resend response. The raw token is never logged — only invitation id,
/// organization and role. A real mailer replaces this class; call sites
/// and the response shape change only by dropping AcceptUrl.
/// </summary>
public sealed partial class ReturnLinkInvitationDelivery(
    ILogger<ReturnLinkInvitationDelivery> logger) : IInvitationDelivery
{
    public Task<string?> DeliverAsync(
        InvitationDeliveryMessage message, CancellationToken ct)
    {
        LogInvitationIssued(
            logger, message.InvitationId, message.OrganizationId, message.Role);
        return Task.FromResult<string?>(
            $"/invitations/{message.RawToken}/accept");
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Invitation {InvitationId} issued for organization " +
                  "{OrganizationId} with role {Role} (v1 stub delivery: " +
                  "accept link returned to inviter, token not logged)")]
    private static partial void LogInvitationIssued(
        ILogger logger, Guid invitationId, Guid organizationId,
        AdPilot.Domain.Role role);
}
