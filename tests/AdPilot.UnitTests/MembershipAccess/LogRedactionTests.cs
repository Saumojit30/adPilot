using AdPilot.Api.Diagnostics;
using Xunit;

namespace AdPilot.UnitTests.MembershipAccess;

/// <summary>
/// Invitation accept tokens travel in the URL path and must never reach
/// logs (T4 forbidden shortcut: never log a raw invitation token).
/// </summary>
public sealed class LogRedactionTests
{
    [Theory]
    [InlineData("/api/v1/invitations/abc123token/accept",
        "/api/v1/invitations/[redacted]/accept")]
    [InlineData("/api/v1/organizations/current/invitations",
        "/api/v1/organizations/current/invitations")]
    [InlineData("/api/v1/audit-logs", "/api/v1/audit-logs")]
    public void Invitation_token_segment_is_redacted(string path, string expected) =>
        Assert.Equal(expected, LogRedaction.RedactPath(path));
}
