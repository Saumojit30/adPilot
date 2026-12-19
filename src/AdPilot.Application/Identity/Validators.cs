using FluentValidation;

namespace AdPilot.Application.Identity;

// FluentValidation validators for identity request DTOs (architecture.md
// section 3). Failures surface as 400 validation.failed with field errors.

public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(r => r.Email)
            .NotEmpty().WithMessage("Email is required.")
            .MaximumLength(320)
            .EmailAddress().WithMessage("Email must be a valid email address.");
        RuleFor(r => r.Password).PasswordPolicy();
        RuleFor(r => r.DisplayName)
            .NotEmpty().WithMessage("Display name is required.")
            .MaximumLength(200);
    }
}

public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(r => r.Email).NotEmpty().MaximumLength(320);
        // No password policy at login: any presented password is verified
        // (and fails generically) rather than rejected for shape.
        RuleFor(r => r.Password).NotEmpty().MaximumLength(128);
    }
}

public sealed class RefreshRequestValidator : AbstractValidator<RefreshRequest>
{
    public RefreshRequestValidator() =>
        RuleFor(r => r.RefreshToken).NotEmpty().MaximumLength(512);
}

public sealed class LogoutRequestValidator : AbstractValidator<LogoutRequest>
{
    public LogoutRequestValidator() =>
        RuleFor(r => r.RefreshToken).NotEmpty().MaximumLength(512);
}

public sealed class CreateOrganizationRequestValidator
    : AbstractValidator<CreateOrganizationRequest>
{
    public CreateOrganizationRequestValidator()
    {
        RuleFor(r => r.Name)
            .NotEmpty().WithMessage("Organization name is required.")
            .MaximumLength(200);
        RuleFor(r => r.ReportingCurrency)
            .NotEmpty().WithMessage("Reporting currency is required.")
            .Length(3).WithMessage("Reporting currency must be a 3-letter code.")
            .Matches("^[A-Za-z]{3}$")
            .WithMessage("Reporting currency must be a 3-letter code.");
        RuleFor(r => r.Sensitivity)
            .Must(s => s is null ||
                       s.Equals("Low", StringComparison.OrdinalIgnoreCase) ||
                       s.Equals("Medium", StringComparison.OrdinalIgnoreCase) ||
                       s.Equals("High", StringComparison.OrdinalIgnoreCase))
            .WithMessage("Sensitivity must be Low, Medium or High.");
    }
}

internal static class PasswordPolicyExtensions
{
    /// <summary>
    /// Password policy pinned by tests (design.md §1): at least 10
    /// characters with upper-case, lower-case and a digit.
    /// </summary>
    public static IRuleBuilderOptions<T, string?> PasswordPolicy<T>(
        this IRuleBuilder<T, string?> rule)
    {
        return rule
            .NotEmpty().WithMessage("Password is required.")
            .MinimumLength(10)
            .WithMessage("Password must be at least 10 characters.")
            .MaximumLength(128)
            .Matches("[A-Z]").WithMessage("Password must contain an upper-case letter.")
            .Matches("[a-z]").WithMessage("Password must contain a lower-case letter.")
            .Matches("[0-9]").WithMessage("Password must contain a digit.");
    }
}
