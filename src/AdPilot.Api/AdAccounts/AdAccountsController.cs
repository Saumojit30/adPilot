using AdPilot.Api.Identity;
using AdPilot.Api.MembershipAccess;
using AdPilot.Application.AdAccounts;
using AdPilot.Application.Tenancy;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.AdAccounts;

/// <summary>
/// Ad-account endpoints (FR-2.1/FR-2.4, US-2). Reads declare
/// adaccounts.read (Viewer+); connect/disconnect declare
/// adaccounts.write (Admin+, T5 decision 4) — permissions, never
/// roles. Tenant comes only from ITenantContext via the EF global
/// filter; another tenant's id returns the identical 404 as a
/// nonexistent id, and the credential never appears in any response.
/// </summary>
[ApiController]
[Route("api/v1/ad-accounts")]
[Authorize]
public sealed class AdAccountsController(
    ListAdAccounts list,
    GetAdAccount get,
    ConnectAdAccount connect,
    DisconnectAdAccount disconnect,
    IValidator<ConnectAdAccountRequest> connectValidator) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = Permissions.AdAccountsRead)]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await list.ExecuteAsync(ct));

    [HttpGet("{id:guid}")]
    [Authorize(Policy = Permissions.AdAccountsRead)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var account = await get.ExecuteAsync(id, ct);
        return account is null
            ? ProblemResults.NotFound(HttpContext, "Ad account not found.")
            : Ok(account);
    }

    [HttpPost]
    [Authorize(Policy = Permissions.AdAccountsWrite)]
    public async Task<IActionResult> Connect(
        ConnectAdAccountRequest request, CancellationToken ct)
    {
        var validation = await connectValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return ProblemResults.Validation(HttpContext, validation);
        }

        var result = await connect.ExecuteAsync(
            request, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? StatusCode(result.Status, result.Value)
            : ProblemResults.FromResult(HttpContext, result);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Permissions.AdAccountsWrite)]
    public async Task<IActionResult> Disconnect(
        Guid id, [FromQuery] bool purge, CancellationToken ct)
    {
        var result = await disconnect.ExecuteAsync(
            id, purge, AuditContextFactory.From(HttpContext), ct);
        return result.IsSuccess
            ? NoContent()
            : ProblemResults.FromResult(HttpContext, result);
    }
}
