using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Devices;
using Reeve.Contracts;

namespace Reeve.Api.Controllers;

/// <summary>Events are momentary and never persisted, so this history log is the only way to review
/// recent button presses and scene activations.</summary>
[ApiController]
[Route("api/events")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DeviceEventsController(IDeviceEventLogQueryService eventLogQueryService) : ReeveControllerBase
{
    private readonly IDeviceEventLogQueryService eventLogQueryService = eventLogQueryService;

    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<DeviceEventLogResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<DeviceEventLogResponse>>> GetEvents(
        [FromQuery] Guid? deviceId,
        [FromQuery] int limit = 100,
        [FromQuery] bool excludeRotations = false,
        CancellationToken cancellationToken = default)
    {
        var events = await eventLogQueryService.GetRecentEventsAsync(CurrentUserId, deviceId, limit, excludeRotations, cancellationToken);
        return Ok(events);
    }
}
