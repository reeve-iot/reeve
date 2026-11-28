using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[Authorize(Policy = PermissionCodes.BabyMonitorManage)]
[ApiController]
[Route("api/baby-monitor")]
public sealed class BabyMonitorController(IBabyMonitorProfileService profiles) : ReeveControllerBase
{
    [HttpGet("profiles")]
    public Task<IActionResult> List(CancellationToken cancellationToken)
        => Run(async userId => Ok(await profiles.ListAsync(userId, cancellationToken)));

    [HttpGet("profiles/{id:guid}")]
    public Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
        => Run(async userId => Ok(await profiles.GetAsync(userId, id, cancellationToken)));

    [HttpGet("profiles/{id:guid}/live-sessions")]
    public Task<IActionResult> LiveSessions(Guid id, CancellationToken cancellationToken)
        => Run(async userId => Ok(await profiles.ListLiveSessionsAsync(userId, id, cancellationToken)));

    [HttpPost("profiles")]
    public Task<IActionResult> Create([FromBody] BabyMonitorProfileRequest request, CancellationToken cancellationToken)
        => Run(async userId =>
        {
            var created = await profiles.CreateAsync(userId, request, cancellationToken);
            return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
        });

    [HttpPut("profiles/{id:guid}")]
    public Task<IActionResult> Update(Guid id, [FromBody] BabyMonitorProfileRequest request, CancellationToken cancellationToken)
        => Run(async userId => Ok(await profiles.UpdateAsync(userId, id, request, cancellationToken)));

    [HttpDelete("profiles/{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        => Run(async userId =>
        {
            await profiles.DeleteAsync(userId, id, cancellationToken);
            return NoContent();
        });

    [HttpGet("candidates")]
    public Task<IActionResult> Candidates([FromQuery] Guid cameraDeviceId, CancellationToken cancellationToken)
        => Run(async userId => Ok(await profiles.GetCandidatesAsync(userId, cameraDeviceId, cancellationToken)));

    [HttpGet("sound-classes")]
    public Task<IActionResult> SoundClasses([FromQuery] Guid cameraDeviceId, CancellationToken cancellationToken)
        => Run(async userId => Ok(await profiles.GetObservedSoundClassesAsync(userId, cameraDeviceId, cancellationToken)));

    private async Task<IActionResult> Run(Func<Guid, Task<IActionResult>> action)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        }

        try
        {
            return await action(userId);
        }
        catch (BabyMonitorDisabledException exception)
        {
            return Conflict(CreateProblemWithCode(StatusCodes.Status409Conflict, BabyMonitorDisabledException.ErrorCode, exception.Message));
        }
        catch (BabyMonitorUnavailableException exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, CreateProblemWithCode(StatusCodes.Status503ServiceUnavailable, BabyMonitorUnavailableException.ErrorCode, exception.Message));
        }
    }
}
