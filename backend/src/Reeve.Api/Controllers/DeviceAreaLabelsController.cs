using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

/// <summary>The names an administrator gave the areas a device reports (a vacuum's rooms).</summary>
[ApiController]
[Route("api/devices/{id:guid}/area-labels")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DeviceAreaLabelsController(IDeviceAreaLabelService areaLabels) : ReeveControllerBase
{
    [HttpGet]
    [ProducesResponseType<DeviceAreaLabelsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceAreaLabelsResponse>> Get(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await areaLabels.GetAsync(userId, id, cancellationToken));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Device not found"));
        }
    }

    [HttpPut]
    [Authorize(Policy = PermissionCodes.DevicesManage)]
    [ProducesResponseType<DeviceAreaLabelsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeviceAreaLabelsResponse>> Set(Guid id, [FromBody] SetDeviceAreaLabelRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await areaLabels.SetAsync(userId, id, request, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Device not found"));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
        catch (DuplicateResourceException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
    }
}
