using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Users;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/users/me/push-devices")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
public sealed class PushDevicesController(IPushDeviceService pushDeviceService) : ReeveControllerBase
{
    private static readonly HashSet<string> ValidPlatforms = new() { "Android", "iOS", "Web" };

    [HttpPost]
    [ProducesResponseType<PushDeviceResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PushDeviceResponse>> RegisterDevice(
        [FromBody] RegisterPushDeviceRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        if (string.IsNullOrWhiteSpace(request.Platform) || !ValidPlatforms.Contains(request.Platform))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Invalid platform. Must be one of: Android, iOS, Web"));
        }

        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Token is required and cannot be empty"));
        }

        var device = await pushDeviceService.RegisterDeviceAsync(userId, request, cancellationToken);

        return CreatedAtAction(
            nameof(RegisterDevice),
            device);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnregisterDevice(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        var deleted = await pushDeviceService.UnregisterDeviceAsync(userId, id, cancellationToken);

        if (!deleted)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Push device not found"));
        }

        return NoContent();
    }

    [HttpGet]
    [ProducesResponseType<List<PushDeviceResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<List<PushDeviceResponse>>> GetDevices(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        var devices = await pushDeviceService.GetUserDevicesAsync(userId, cancellationToken);

        return Ok(devices);
    }
}
