using System.Text.RegularExpressions;

namespace AdPilot.Api.Diagnostics;

/// <summary>
/// Log redaction for bearer credentials in URL paths (T4): the
/// invitation accept token travels in the path
/// (/invitations/{token}/accept) and must never reach logs — a leaked
/// log line would be a live invite link. Applied to Serilog request
/// logging and the exception middleware; framework path logs are
/// suppressed to Warning in Program.cs for the same reason.
/// </summary>
public static partial class LogRedaction
{
    public static string RedactPath(string path) =>
        InvitationTokenRegex().Replace(path, "/invitations/[redacted]/accept");

    [GeneratedRegex(@"/invitations/[^/]+/accept")]
    private static partial Regex InvitationTokenRegex();
}
