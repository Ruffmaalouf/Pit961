using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GarageOS.Api.Controllers;

/// <summary>
/// Fix round (QA M2). Read-only profile of the caller's own garage (name, currency, timezone)
/// for every garage role. There is no garage id in the route: it always comes from the
/// authenticated tenant context, so another garage's profile is unreachable by construction.
/// </summary>
[ApiController]
[Route("api/v1/garage")]
[Authorize(Policy = "GarageTenant")]
public sealed class GarageController(IGarageProfileQueryRepository profiles, ICurrentTenant currentTenant) : ControllerBase
{
    [HttpGet("profile")]
    public async Task<ActionResult<GarageProfileDto>> GetProfile(CancellationToken ct)
    {
        var profile = await profiles.GetAsync(currentTenant.GarageId, ct);
        return profile is null
            ? NotFound()
            : Ok(new GarageProfileDto(
                profile.Name, profile.Currency, profile.Timezone,
                profile.DiscountLimitPercent, profile.EstimateApprovalThreshold));
    }
}
