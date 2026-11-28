using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

[Authorize(AuthenticationSchemes = SessionCookieDefaults.SchemeName, Policy = AuthorizationPolicies.AccessToken)]
[SessionCookieOnly]
[ApiController]
[Route("api/baby-monitor")]
public sealed class BabyMonitorSessionsController(IBabyMonitorSessionService sessions) : ReeveControllerBase
{
    [HttpGet("profiles/mine")]
    public Task<IActionResult> Mine(CancellationToken cancellationToken)
        => Run(async userId => Ok(await sessions.ListMineAsync(userId, cancellationToken)));

    [HttpPost("profiles/{id:guid}/sessions")]
    public Task<IActionResult> Start(Guid id, [FromBody] BabyMonitorStartSessionRequest request, CancellationToken cancellationToken)
        => Run(async userId =>
        {
            var response = await sessions.StartAsync(userId, id, request, cancellationToken);
            return Created($"/api/baby-monitor/profiles/{id}/sessions/{response.SessionId}", response);
        });

    [HttpPut("profiles/{id:guid}/sessions/{sessionId:guid}/heartbeat")]
    public Task<IActionResult> Heartbeat(Guid id, Guid sessionId, CancellationToken cancellationToken)
        => Run(async userId => Ok(await sessions.HeartbeatAsync(userId, id, sessionId, cancellationToken)));

    [HttpDelete("profiles/{id:guid}/sessions/{sessionId:guid}")]
    public Task<IActionResult> End(Guid id, Guid sessionId, CancellationToken cancellationToken)
        => Run(async userId => { await sessions.EndAsync(userId, id, sessionId, cancellationToken); return NoContent(); });

    [HttpGet("profiles/{id:guid}/state")]
    public Task<IActionResult> State(Guid id, CancellationToken cancellationToken)
        => Run(async userId => Ok(await sessions.GetStateAsync(userId, id, cancellationToken)));

    [HttpPost("profiles/{id:guid}/episodes/{episodeId:guid}/acknowledge")]
    public Task<IActionResult> Acknowledge(Guid id, Guid episodeId, CancellationToken cancellationToken)
        => Run(async userId => { await sessions.AcknowledgeAsync(userId, id, episodeId, cancellationToken); return Accepted(); });

    [HttpPost("profiles/{id:guid}/sessions/{sessionId:guid}/test-alert")]
    public Task<IActionResult> TestAlert(Guid id, Guid sessionId, CancellationToken cancellationToken)
        => Run(async userId => { await sessions.RequestTestAlertAsync(userId, id, sessionId, cancellationToken); return Accepted(); });

    private async Task<IActionResult> Run(Func<Guid, Task<IActionResult>> action)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));
        try { return await action(userId); }
        catch (BabyMonitorDisabledException exception) { return Conflict(CreateProblemWithCode(409, BabyMonitorDisabledException.ErrorCode, exception.Message)); }
        catch (BabyMonitorSessionUnknownException exception) { return NotFound(CreateProblemWithCode(404, BabyMonitorSessionUnknownException.ErrorCode, exception.Message)); }
        catch (BabyMonitorAccessRevokedException exception) { return StatusCode(403, CreateProblemWithCode(403, BabyMonitorAccessRevokedException.ErrorCode, exception.Message)); }
        catch (BabyMonitorUnavailableException exception) { return StatusCode(503, CreateProblemWithCode(503, BabyMonitorUnavailableException.ErrorCode, exception.Message)); }
        catch (BabyMonitorSessionLimitException exception) { return Conflict(CreateProblemWithCode(409, BabyMonitorSessionLimitException.ErrorCode, exception.Message)); }
        catch (BabyMonitorEpisodeNotCurrentException exception) { return Conflict(CreateProblemWithCode(409, BabyMonitorEpisodeNotCurrentException.ErrorCode, exception.Message)); }
        catch (BabyMonitorTestAlertRateLimitedException exception) { return StatusCode(429, CreateProblemWithCode(429, BabyMonitorTestAlertRateLimitedException.ErrorCode, exception.Message)); }
    }
}
