using FluentValidation;

namespace AdPilot.Application.MembershipAccess;

// FluentValidation validators for T4 request DTOs; failures surface as
// 400 validation.failed with field errors (api-contract conventions).

public sealed class CreateInvitationRequestValidator
    : AbstractValidator<CreateInvitationRequest>
{
    public CreateInvitationRequestValidator()
    {
        RuleFor(r => r.Email)
            .NotEmpty().WithMessage("Email is required.")
            .MaximumLength(320)
            .EmailAddress().WithMessage("Email must be a valid email address.");
        RuleFor(r => r.Role).RoleName();
    }
}

public sealed class SwitchOrganizationRequestValidator
    : AbstractValidator<SwitchOrganizationRequest>
{
    public SwitchOrganizationRequestValidator()
    {
        RuleFor(r => r.OrganizationId)
            .NotNull().WithMessage("Organization id is required.")
            .NotEqual(Guid.Empty).WithMessage("Organization id is required.");
        RuleFor(r => r.RefreshToken).NotEmpty().MaximumLength(512);
    }
}

public sealed class ChangeMemberRoleRequestValidator
    : AbstractValidator<ChangeMemberRoleRequest>
{
    public ChangeMemberRoleRequestValidator() => RuleFor(r => r.Role).RoleName();
}

internal static class RoleValidationExtensions
{
    public static IRuleBuilderOptions<T, string?> RoleName<T>(
        this IRuleBuilder<T, string?> rule) =>
        rule.NotEmpty().WithMessage("Role is required.")
            .Must(value => RoleParsing.TryParse(value, out _))
            .WithMessage("Role must be Owner, Admin, Analyst or Viewer.");
}
