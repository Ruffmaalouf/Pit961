using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GarageOS.Api.Controllers;

/// <summary>
/// Staff directory reads for assignment pickers. Exposes id + name only -- never email,
/// role, contact details or anything else from the users table. Tenant-scoped through
/// IUserQueryRepository (AppDbContext's global query filter); readable by every garage role.
/// </summary>
[ApiController]
[Route("api/v1/users")]
[Authorize(Policy = "GarageTenant")]
public sealed class UsersController(IUserQueryRepository usersRead) : ControllerBase
{
    /// <summary>Active mechanics of the caller's garage, ordered by name.</summary>
    [HttpGet("mechanics")]
    public async Task<ActionResult<IReadOnlyList<MechanicDto>>> ListMechanics(CancellationToken ct)
    {
        var mechanics = await usersRead.ListActiveMechanicsAsync(ct);
        return Ok(mechanics.Select(m => new MechanicDto(m.Id, m.Name)).ToList());
    }
}
