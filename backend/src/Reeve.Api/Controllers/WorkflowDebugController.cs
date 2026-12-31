using Reeve.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Abstractions;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.Controllers;

/// <summary>Step-through workflow debugger. The class-level policy is a base gate; several actions
/// additionally require the caller to own the session or hold home.manage, checked in the action itself.</summary>
[ApiController]
[Route("api/workflows")]
[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowDebugController(IWorkflowDebugSessions debugSessions) : ReeveControllerBase
{
    internal const string DebugSessionNotFoundMessage = "Debug session not found";

    internal const string InputsNotAnObjectText = "inputParametersJson must be a JSON object.";

    /// <summary>Create an Idle debug session for the given workflow. Returns the session with Status = Idle.</summary>
    [HttpPost("{workflowId:guid}/debug-sessions")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<WorkflowDebugSessionView>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowDebugSessionView>> CreateDebugSession(
        Guid workflowId,
        [FromBody] CreateDebugSessionRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        var session = await debugSessions.CreateAsync(
            workflowId, userId, request?.BreakpointNodeIds ?? [], cancellationToken);

        return CreatedAtAction(nameof(GetDebugSession), new { sessionId = session.Id }, session);
    }

    /// <summary>Starts the session's run in the background and answers once admission has decided: 202, or the refusal
    /// with the session ended. The engine emits SignalR pause events as the run goes.</summary>
    [HttpPost("debug-sessions/{sessionId:guid}/execute")]
    [RefusesDeviceFilteredToken]
    [ProducesResponseType<WorkflowDebugSessionView>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<WorkflowDebugSessionView>> ExecuteDebugSession(
        Guid sessionId,
        [FromBody] ExecuteDebugSessionRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        var session = await debugSessions.FindAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        if (session.OwnerUserId != userId)
            return Forbid();

        if (!TryReadInputs(request?.InputParametersJson, out var inputs))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, InputsNotAnObjectText));

        return await debugSessions.StartAsync(session, inputs, cancellationToken) switch
        {
            WorkflowDebugStart.Started => Accepted(
                uri: (string?)null, await debugSessions.FindAsync(session.Id, cancellationToken) ?? session),
            WorkflowDebugStart.Refused refused => Conflict(CreateProblem(StatusCodes.Status409Conflict,
                $"The run was not started: {refused.Outcome} ({refused.Reason}).")),
            WorkflowDebugStart.AlreadyStarted started => Conflict(CreateProblem(StatusCodes.Status409Conflict,
                $"The debug session was already started: it is {started.Status}.")),
            var start => throw new InvalidOperationException($"Unknown debug start {start}."),
        };
    }

    internal static bool TryReadInputs(string? inputParametersJson, out Dictionary<string, object?>? inputs)
    {
        try
        {
            inputs = string.IsNullOrWhiteSpace(inputParametersJson)
                ? null
                : JsonSerializer.Deserialize<Dictionary<string, object?>>(inputParametersJson);
            return true;
        }
        catch (JsonException)
        {
            inputs = null;
            return false;
        }
    }

    /// <summary>Return the current state of a debug session.</summary>
    [HttpGet("debug-sessions/{sessionId:guid}")]
    [ProducesResponseType<WorkflowDebugSessionView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowDebugSessionView>> GetDebugSession(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var session = await debugSessions.FindAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        var isOwner = session.OwnerUserId == userId;
        var hasHomeManage = User.HasClaim(
            AuthenticationConstants.PermissionsClaim,
            PermissionCodes.HomeManage);

        if (!isOwner && !hasHomeManage)
            return Forbid();

        return Ok(session);
    }

    /// <summary>Return snapshots captured for a debug session, ordered by capture time ascending.</summary>
    [HttpGet("debug-sessions/{sessionId:guid}/snapshots")]
    [ProducesResponseType<IReadOnlyList<WorkflowDebugSnapshotView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<WorkflowDebugSnapshotView>>> GetDebugSessionSnapshots(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var session = await debugSessions.FindAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        var isOwner = session.OwnerUserId == userId;
        var hasHomeManage = User.HasClaim(
            AuthenticationConstants.PermissionsClaim,
            PermissionCodes.HomeManage);

        if (!isOwner && !hasHomeManage)
            return Forbid();

        var snapshots = await debugSessions.SnapshotsAsync(sessionId, cancellationToken);
        return Ok(snapshots);
    }

    /// <summary>Kill the in-flight run (if running/paused) then delete the session and all its snapshots.</summary>
    [HttpDelete("debug-sessions/{sessionId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> DeleteDebugSession(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        var session = await debugSessions.FindAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        var isOwner = session.OwnerUserId == userId;
        var hasHomeManage = User.HasClaim(
            AuthenticationConstants.PermissionsClaim,
            PermissionCodes.HomeManage);

        if (!isOwner && !hasHomeManage)
            return Forbid();

        var deleted = await debugSessions.DeleteAsync(sessionId, cancellationToken);
        return deleted.Outcome switch
        {
            WorkflowDebugAnswerOutcome.Applied => NoContent(),
            WorkflowDebugAnswerOutcome.NotFound => NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage)),
            WorkflowDebugAnswerOutcome.Unconfirmed => StatusCode(StatusCodes.Status504GatewayTimeout,
                CreateProblem(StatusCodes.Status504GatewayTimeout, "The replica holding the run did not confirm the kill; read the session.")),
            _ => Conflict(CreateProblem(StatusCodes.Status409Conflict,
                $"The debug session was not deleted: {deleted.Outcome} while {deleted.Status}.")),
        };
    }
}
