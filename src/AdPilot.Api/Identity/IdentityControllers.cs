using AdPilot.Api.MembershipAccess;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.Identity;

// T2 identity endpoints (FR-1.1/FR-1.2, api-contract.md). Controllers
// only validate + map; all logic lives in Application use cases and
// the Api never queries the database directly (architecture.md §2).

[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController(
    RegisterUser register,
    LoginUser login,
    RefreshSession refresh,
    LogoutUser logout,
    SwitchOrganization switchOrganization,
    IValidator<RegisterRequest> registerValidator,
    IValidator<LoginRequest> loginValidator,
    IValidator<RefreshRequest> refreshValidator,
    IValidator<LogoutRequest> logoutValidator,
    IValidator<SwitchOrganizationRequest> switchValidator,
    ITenantContext tenant) : ControllerBase
{
    [HttpPost("register")]
    [AllowAnonymous]
    public async Task<IActionResult> Register(
        RegisterRequest request, CancellationToken ct)
    {
        var validation = await registerValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await register.ExecuteAsync(request, ct);
        return result.IsSuccess
            ? StatusCode(result.Status, result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken ct)
    {
        var validation = await loginValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await login.ExecuteAsync(
            request, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh(RefreshRequest request, CancellationToken ct)
    {
        var validation = await refreshValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await refresh.ExecuteAsync(request, ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    // Authenticated-only (allow-listed, design §2): the caller may hold
    // a no-org token; membership re-validation inside the use case is
    // the authorization. The named organization is a request, never
    // trusted context.
    [HttpPost("switch-organization")]
    [Authorize]
    public async Task<IActionResult> SwitchOrganization(
        SwitchOrganizationRequest request, CancellationToken ct)
    {
        var validation = await switchValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await switchOrganization.ExecuteAsync(
            request, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(LogoutRequest request, CancellationToken ct)
    {
        var validation = await logoutValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        await logout.ExecuteAsync(tenant.UserId!.Value, request, ct);
        return NoContent();
    }
}

[ApiController]
[Route("api/v1/organizations")]
[Authorize]
public sealed class OrganizationsController(
    CreateOrganization createOrganization,
    IValidator<CreateOrganizationRequest> validator,
    ITenantContext tenant) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(
        CreateOrganizationRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await createOrganization.ExecuteAsync(
            tenant.UserId!.Value, request, ct);
        return result.IsSuccess
            ? StatusCode(result.Status, result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }
}

[ApiController]
[Route("api/v1/me")]
[Authorize]
public sealed class MeController(GetMe getMe, ITenantContext tenant) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var result = await getMe.ExecuteAsync(
            tenant.UserId!.Value, tenant.OrganizationId, ct);
        return result.IsSuccess
            ? Ok(result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }
}

