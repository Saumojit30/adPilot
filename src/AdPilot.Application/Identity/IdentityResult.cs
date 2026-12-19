namespace AdPilot.Application.Identity;

/// <summary>
/// Use-case outcome: either a value, or a problem-details-ready failure
/// with a stable code (architecture.md section 3). Controllers map this
/// to HTTP; use cases never see HTTP types.
/// </summary>
public sealed class IdentityResult<T>
{
    private IdentityResult(T? value, int status, string? code, string? detail)
    {
        Value = value;
        Status = status;
        Code = code;
        Detail = detail;
    }

    public T? Value { get; }
    public int Status { get; }
    public string? Code { get; }
    public string? Detail { get; }
    public bool IsSuccess => Code is null;

    public static IdentityResult<T> Success(T value, int status = 200) =>
        new(value, status, null, null);

    public static IdentityResult<T> Failure(int status, string code, string detail) =>
        new(default, status, code, detail);
}

public static class IdentityErrors
{
    // One generic body for wrong email and wrong password alike: the
    // response must not reveal which field failed or whether the
    // account exists (specs/identity).
    public static IdentityResult<T> InvalidCredentials<T>() =>
        IdentityResult<T>.Failure(
            401, "auth.invalid_credentials", "Email or password is incorrect.");

    public static IdentityResult<T> InvalidRefreshToken<T>() =>
        IdentityResult<T>.Failure(
            401, "auth.invalid_refresh_token", "Refresh token is invalid or expired.");

    public static IdentityResult<T> RefreshReuseDetected<T>() =>
        IdentityResult<T>.Failure(
            401,
            "auth.refresh_reuse_detected",
            "Refresh token reuse detected; all sessions in the chain were revoked.");

    public static IdentityResult<T> EmailTaken<T>() =>
        IdentityResult<T>.Failure(
            409, "auth.email_taken", "An account with this email already exists.");
}
