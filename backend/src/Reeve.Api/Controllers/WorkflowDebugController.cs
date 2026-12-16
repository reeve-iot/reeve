using Microsoft.AspNetCore.Authorization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Debug;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Api.Controllers;

/// <summary>Step-through workflow debugger. The class-level policy is a base gate; several actions
/// additionally require the caller to own the session or hold home.manage, checked in the action itself.</summary>
[ApiController]
[Route("api/workflows")]
[Authorize(Policy = PermissionCodes.AutomationsManage)]
public sealed class WorkflowDebugController(
    IWorkflowDebugSessionService debugSessionService,
    IWorkflowDebugStarts debugStarts,
    Reeve.Api.Automations.WorkflowDebugStartRouter debugStartRouter) : ReeveControllerBase
{
    internal const string DebugSessionNotFoundMessage = "Debug session not found";

    internal const string InputsNotAnObjectText = "inputParametersJson must be a JSON object.";

    private readonly IWorkflowDebugSessionService _debugSessionService = debugSessionService;

    /// <summary>Create an Idle debug session for the given workflow. Returns the session with Status = Idle.</summary>
    [HttpPost("{workflowId:guid}/debug-sessions")]
    [ProducesResponseType<WorkflowDebugSessionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowDebugSessionResponse>> CreateDebugSession(
        Guid workflowId,
        [FromBody] CreateDebugSessionRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        var session = await _debugSessionService.CreateAsync(workflowId, userId, cancellationToken);

        if (request?.BreakpointNodeIds is { Count: > 0 })
        {
            await _debugSessionService.SetBreakpointsAsync(session.Id, request.BreakpointNodeIds, cancellationToken);
            session = (await _debugSessionService.GetAsync(session.Id, cancellationToken))!;
        }

        return CreatedAtAction(nameof(GetDebugSession), new { sessionId = session.Id }, session);
    }

    /// <summary>Starts the session's run in the background and answers once admission has decided: 202, or the refusal
    /// with the session ended. The engine emits SignalR pause events as the run goes.</summary>
    [HttpPost("debug-sessions/{sessionId:guid}/execute")]
    [ProducesResponseType<WorkflowDebugSessionResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<WorkflowDebugSessionResponse>> ExecuteDebugSession(
        Guid sessionId,
        [FromBody] ExecuteDebugSessionRequest? request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token"));

        var session = await _debugSessionService.GetAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        if (session.OwnerUserId != userId)
            return Forbid();

        if (!TryReadInputs(request?.InputParametersJson, out var inputs))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, InputsNotAnObjectText));

        var forwarded = await debugStartRouter.StartAtPoolHostAsync(
            session.WorkflowId, userId, Reeve.Api.Flows.FlowSubmitRouter.PatTokenIdOf(User), sessionId, request?.InputParametersJson, cancellationToken);
        return forwarded ?? await ExecuteHereAsync(_debugSessionService, debugStarts, session, inputs, cancellationToken);
    }

    internal static async Task<ActionResult> ExecuteHereAsync(
        IWorkflowDebugSessionService sessions,
        IWorkflowDebugStarts starts,
        WorkflowDebugSessionResponse session,
        IReadOnlyDictionary<string, object?>? inputs,
        CancellationToken cancellationToken)
    {
        var admission = await starts.StartAsync(session.Id, session.WorkflowId, inputs, cancellationToken);
        if (admission.Kind is WorkflowAdmissionDecisionKind.Failed or WorkflowAdmissionDecisionKind.Refused)
        {
            if (admission.Exception is { } refusal)
                ExceptionDispatchInfo.Capture(refusal).Throw();
            return new ConflictObjectResult(CreateProblem(StatusCodes.Status409Conflict,
                $"The run was not started: {admission.Outcome} ({admission.Reason})."));
        }

        var refreshed = await sessions.GetAsync(session.Id, cancellationToken) ?? session;
        return new AcceptedResult(location: null, refreshed);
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
    [ProducesResponseType<WorkflowDebugSessionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WorkflowDebugSessionResponse>> GetDebugSession(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var session = await _debugSessionService.GetAsync(sessionId, cancellationToken);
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
    [ProducesResponseType<IReadOnlyList<WorkflowDebugSnapshotResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<WorkflowDebugSnapshotResponse>>> GetDebugSessionSnapshots(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var session = await _debugSessionService.GetAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        var isOwner = session.OwnerUserId == userId;
        var hasHomeManage = User.HasClaim(
            AuthenticationConstants.PermissionsClaim,
            PermissionCodes.HomeManage);

        if (!isOwner && !hasHomeManage)
            return Forbid();

        var snapshots = await _debugSessionService.GetSnapshotsAsync(sessionId, cancellationToken);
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

        var session = await _debugSessionService.GetAsync(sessionId, cancellationToken);
        if (session is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage));

        var isOwner = session.OwnerUserId == userId;
        var hasHomeManage = User.HasClaim(
            AuthenticationConstants.PermissionsClaim,
            PermissionCodes.HomeManage);

        if (!isOwner && !hasHomeManage)
            return Forbid();

        var deleted = await _debugSessionService.DeleteAsync(sessionId, force: false, cancellationToken);
        return deleted.Outcome switch
        {
            WorkflowDebugCommandOutcome.Applied => NoContent(),
            WorkflowDebugCommandOutcome.NotFound => NotFound(CreateProblem(StatusCodes.Status404NotFound, DebugSessionNotFoundMessage)),
            WorkflowDebugCommandOutcome.Unconfirmed => StatusCode(StatusCodes.Status504GatewayTimeout,
                CreateProblem(StatusCodes.Status504GatewayTimeout, "The replica holding the run did not confirm the kill; read the session.")),
            _ => Conflict(CreateProblem(StatusCodes.Status409Conflict,
                $"The debug session was not deleted: {deleted.Outcome} while {deleted.Status}.")),
        };
    }
}
