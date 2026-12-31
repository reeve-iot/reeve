using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Dependents;
using Reeve.Application.Geofences;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[Authorize(Policy = PermissionCodes.GeofencesView)]
[ApiController]
[Route("api/[controller]")]
public sealed class GeofencesController(IGeofenceService geofenceService) : ReeveControllerBase
{
    private readonly IGeofenceService geofenceService = geofenceService;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyCollection<GeofenceResponse>>> GetGeofences(CancellationToken cancellationToken)
    {
        var result = await geofenceService.GetGeofencesAsync(cancellationToken);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<GeofenceResponse>> GetGeofence(Guid id, CancellationToken cancellationToken)
    {
        var result = await geofenceService.GetGeofenceAsync(id, cancellationToken);
        if (result == null)
        {
            return NotFound();
        }

        return Ok(result);
    }

    [Authorize(Policy = PermissionCodes.GeofencesManage)]
    [HttpPost]
    public async Task<ActionResult<GeofenceResponse>> CreateGeofence([FromBody] CreateGeofenceRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            var result = await geofenceService.CreateGeofenceAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(GetGeofence), new { id = result.Id }, result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [Authorize(Policy = PermissionCodes.GeofencesManage)]
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> UpdateGeofence(Guid id, [FromBody] UpdateGeofenceRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await geofenceService.UpdateGeofenceAsync(id, request, cancellationToken);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [Authorize(Policy = PermissionCodes.GeofencesManage)]
    [HttpGet("{id:guid}/dependents")]
    public async Task<ActionResult<IReadOnlyList<DependentResponse>>> GetGeofenceDependents(Guid id,
        [FromServices] IDependentsReader dependents, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await dependents.OfGeofenceAsync(userId, id, cancellationToken));
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [Authorize(Policy = PermissionCodes.GeofencesManage)]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteGeofence(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await geofenceService.DeleteGeofenceAsync(id, cancellationToken);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }
}
