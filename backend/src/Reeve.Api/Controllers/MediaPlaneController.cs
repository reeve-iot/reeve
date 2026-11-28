using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Cameras;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

/// <summary>The media plane's operator surface. The class gate denies a method added here by default;
/// the service re-checks <c>cameras.media.view</c> per read, so neither layer alone is the whole story.</summary>
[ApiController]
[Route("api/admin/media-plane")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[Authorize(Policy = PermissionCodes.CamerasMediaView)]
public sealed class MediaPlaneController(IMediaPlaneAdministrationService mediaPlane) : ReeveControllerBase
{
    [HttpGet("status")]
    [ProducesResponseType<MediaPlaneStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> GetStatus(CancellationToken cancellationToken) =>
        RunAsync(userId => mediaPlane.GetStatusAsync(userId, cancellationToken));

    /// <summary>The figures the TURN decision reads. Read-only under the class gate's view.</summary>
    [HttpGet("viewer-stats")]
    [ProducesResponseType<MediaPlaneViewerStatsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> GetViewerStats(
        [FromQuery] string? window, CancellationToken cancellationToken)
    {
        var chosen = window ?? MediaPlaneViewerStatsWindows.Default;
        if (!MediaPlaneViewerStatsWindows.TryResolve(chosen, out _))
        {
            return Task.FromResult<IActionResult>(BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest,
                $"window must be one of {string.Join(", ", MediaPlaneViewerStatsWindows.Names)}")));
        }

        return RunAsync(userId => mediaPlane.GetViewerStatsAsync(userId, chosen, cancellationToken));
    }

    [HttpGet("cameras")]
    [ProducesResponseType<MediaPlaneCamerasResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> GetCameras(CancellationToken cancellationToken) =>
        RunAsync(userId => mediaPlane.GetCamerasAsync(userId, cancellationToken));

    [HttpGet("hardware")]
    [ProducesResponseType<MediaPlaneHardwareResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> GetHardware(
        [FromQuery] bool refresh, CancellationToken cancellationToken) =>
        RunAsync(userId => mediaPlane.GetHardwareAsync(userId, refresh, cancellationToken));

    /// <summary>Turning a rung off here turns it off for every viewer in the household, so the route takes
    /// its own permission on top of the class gate's view. The service re-checks both against live grants.</summary>
    [Authorize(Policy = PermissionCodes.CamerasMediaManage)]
    [HttpPut("switches")]
    [ProducesResponseType<MediaPlaneStatusResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> UpdateSwitches(
        [FromBody] UpdateMediaPlaneSwitchesRequest request, CancellationToken cancellationToken) =>
        RunAsync(userId => mediaPlane.UpdateSwitchesAsync(userId, request, cancellationToken));

    private async Task<IActionResult> RunAsync<TResult>(Func<Guid, Task<TResult>> call)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return Ok(await call(userId));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }
}
