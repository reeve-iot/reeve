using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Http;
using Reeve.Application.Locations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Controllers;

[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[ApiController]
[Route("api/[controller]")]
public sealed class LocationsController(ILocationService locationService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [HttpPost("me")]
    public async Task<IActionResult> UpdateMyLocation([FromBody] UpdateUserLocationRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        Guid? accessTokenId = Guid.TryParse(User.FindFirst(PatScopeClaims.TokenIdClaim)?.Value, out var tokenId) ? tokenId : null;
        return await AcceptedAction.RunAsync(HttpContext, async limit =>
        {
            await locationService.UpdateLocationAsync(userId, accessTokenId, request, limit);
            return NoContent();
        });
    }

    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [HttpGet("me/latest")]
    public async Task<ActionResult<UserLocationResponse>> GetMyLatestLocation([FromQuery] DeviceKind? deviceKind, [FromQuery] string? reporterLabel, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        var result = await locationService.GetLatestUserLocationAsync(userId, deviceKind, ReporterLabels.ResolveFilter(reporterLabel), cancellationToken);
        if (result == null)
        {
            return NotFound();
        }
        return Ok(result);
    }

    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [HttpGet("me/history")]
    public async Task<ActionResult<IReadOnlyCollection<UserLocationResponse>>> GetMyHistory([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int limit = 100, [FromQuery] DeviceKind? deviceKind = null, [FromQuery] string? reporterLabel = null, CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        var result = await locationService.GetUserLocationsAsync(userId, from, to, limit, deviceKind, ReporterLabels.ResolveFilter(reporterLabel), cancellationToken);
        return Ok(result);
    }

    /// <summary>The caller's own handsets, one row each. Ungated on purpose — it is the caller's own data, and
    /// <c>me/latest</c> collapses several handsets into whichever reported most recently.</summary>
    [Authorize(Policy = ReeveAuthorizationPolicies.OwnerSelfService)]
    [HttpGet("me/devices/latest")]
    public async Task<ActionResult<IReadOnlyCollection<UserLocationResponse>>> GetMyLatestDeviceLocations(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        var result = await locationService.GetLatestUserLocationsAsync(userId: userId, cancellationToken: cancellationToken);
        return Ok(result);
    }

    [Authorize(Policy = PermissionCodes.LocationsView)]
    [HttpGet("users/latest")]
    public async Task<ActionResult<IReadOnlyCollection<UserLocationResponse>>> GetLatestUserLocations([FromQuery] DeviceKind? deviceKind, [FromQuery] string? reporterLabel, CancellationToken cancellationToken)
    {
        var result = await locationService.GetLatestUserLocationsAsync(deviceKind, ReporterLabels.ResolveFilter(reporterLabel), cancellationToken: cancellationToken);
        return Ok(result);
    }

    [Authorize(Policy = PermissionCodes.LocationsView)]
    [HttpGet("user/{userId:guid}/latest")]
    public async Task<ActionResult<UserLocationResponse>> GetUserLatestLocation(Guid userId, [FromQuery] DeviceKind? deviceKind, [FromQuery] string? reporterLabel, CancellationToken cancellationToken)
    {
        var result = await locationService.GetLatestUserLocationAsync(userId, deviceKind, ReporterLabels.ResolveFilter(reporterLabel), cancellationToken);
        if (result == null)
        {
            return NotFound();
        }
        return Ok(result);
    }

    [Authorize(Policy = PermissionCodes.LocationsView)]
    [HttpGet("user/{userId:guid}/history")]
    public async Task<ActionResult<IReadOnlyCollection<UserLocationResponse>>> GetUserHistory(Guid userId, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int limit = 100, [FromQuery] DeviceKind? deviceKind = null, [FromQuery] string? reporterLabel = null, CancellationToken cancellationToken = default)
    {
        var result = await locationService.GetUserLocationsAsync(userId, from, to, limit, deviceKind, ReporterLabels.ResolveFilter(reporterLabel), cancellationToken);
        return Ok(result);
    }
}
