using AdPilot.Application.AdAccounts;
using AdPilot.Application.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AdPilot.Api.AdAccounts;

/// <summary>
/// Sample tenant endpoint proving T3 plumbing end to end (design §7):
/// read-only, creates nothing (T5 owns connect/sync). Declares the
/// adaccounts.read permission (Viewer+), never a role. Tenant comes
/// only from ITenantContext via the EF global filter; another
/// tenant's id returns the identical 404 as a nonexistent id, and a
/// no-org token is rejected 403 tenant.forbidden by the authorization
/// failure path (decision 5) before reaching here.
/// </summary>
[ApiController]
[Route("api/v1/ad-accounts")]
[Authorize(Policy = Permissions.AdAccountsRead)]
public sealed class AdAccountsController(
    ListAdAccounts list, GetAdAccount get) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await list.ExecuteAsync(ct));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var account = await get.ExecuteAsync(id, ct);
        return account is null
            ? Identity.ProblemResults.NotFound(HttpContext, "Ad account not found.")
            : Ok(account);
    }
}
