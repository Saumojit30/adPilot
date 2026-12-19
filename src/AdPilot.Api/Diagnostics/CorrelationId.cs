namespace AdPilot.Api.Diagnostics;

/// <summary>
/// Correlation ID rules (NFR-8): the browser may send X-Correlation-Id; it is
/// echoed back unchanged when it is a sane token, otherwise a new one is made.
/// </summary>
public static class CorrelationId
{
    public const string HeaderName = "X-Correlation-Id";
    public const int MaxLength = 128;

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= MaxLength
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static string Resolve(string? supplied) =>
        IsValid(supplied) ? supplied! : Guid.NewGuid().ToString("N");
}
