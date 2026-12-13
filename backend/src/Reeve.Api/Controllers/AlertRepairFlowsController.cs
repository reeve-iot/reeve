using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Plugins;
using Reeve.Application.Repairs;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Controllers;

/// <summary>The guided repair flows an alert can offer. Starting or driving one needs the act permission of the alert's
/// kind, as the other actions on it do; an alert the caller cannot see is not found.</summary>
[ApiController]
[Route("api/alerts/{id:guid}/repair")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class AlertRepairFlowsController(
    IAlertQuery alerts,
    IRepairFlowOrchestrator repairFlowOrchestrator,
    FlowSubmitRouter submitRouter,
    IFlowStartPlacement startPlacement) : ReeveControllerBase
{
    /// <summary>Start the repair flow associated with an issue.</summary>
    [HttpPost("start")]
    [ProducesResponseType<RepairFlowStartResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> StartRepairFlow(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }
        if (await RefuseUnlessMayActAsync(id, goneIfMissing: false, cancellationToken) is { } refused)
        {
            return refused;
        }
        var placement = await startPlacement.ForRepairAsync(id, cancellationToken);
        return await submitRouter.StartAsync(
            FlowSubmitRouter.RepairFlowStart,
            placement,
            new FlowStartEnvelope<RepairFlowStartCall>(userId, new RepairFlowStartCall(id), FlowSubmitRouter.PatTokenIdOf(User)),
            FlowStartJsonContext.Repair,
            FlowSubmitRouter.PooledStartWait,
            FlowSubmitRouter.RepairStartNoAnswerText,
            ct => StartRepairFlowHereAsync(repairFlowOrchestrator, userId, id, ct),
            cancellationToken);
    }

    internal static async Task<ObjectResult> StartRepairFlowHereAsync(
        IRepairFlowOrchestrator orchestrator, Guid userId, Guid alertId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await orchestrator.StartAsync(userId, alertId, cancellationToken);
            return new OkObjectResult(new RepairFlowStartResponse(result.FlowId, StepToDto(result.FirstStep)));
        }
        catch (ArgumentException ex)
        {
            return new NotFoundObjectResult(CreateProblem(StatusCodes.Status404NotFound, ex.Message));
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
            return new BadRequestObjectResult(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    /// <summary>Submit the current step in a repair flow. Runs on the process that owns the flow, wherever the
    /// request arrives.</summary>
    [HttpPost("{flowId}/submit")]
    [ProducesResponseType<RepairFlowSubmitResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status410Gone)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> SubmitRepairFlow(
        Guid id,
        string flowId,
        [FromBody] RepairFlowSubmitRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }

        FlowPlacement placement;
        try
        {
            if (await RefuseUnlessFlowBelongsAndMayActAsync(userId, id, flowId, cancellationToken) is { } refused)
            {
                return refused;
            }

            placement = await repairFlowOrchestrator.GetPlacementAsync(userId, flowId, cancellationToken);
        }
        catch (Exception ex) when (MapSubmitException(ex) is { } mapped)
        {
            return mapped;
        }

        return await submitRouter.SubmitAsync(
            FlowSubmitRouter.RepairFlowSubmit,
            placement,
            new FlowSubmitEnvelope<RepairFlowSubmitRequest>(userId, flowId, request, FlowSubmitRouter.PatTokenIdOf(User)),
            (from, ct) => repairFlowOrchestrator.TryAdoptAsync(flowId, from, ct),
            ct => SubmitRepairFlowHereAsync(repairFlowOrchestrator, userId, flowId, request, ct),
            cancellationToken);
    }

    internal static async Task<ObjectResult> SubmitRepairFlowHereAsync(
        IRepairFlowOrchestrator orchestrator,
        Guid userId,
        string flowId,
        RepairFlowSubmitRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await orchestrator.SubmitAsync(userId, flowId, request.StepId, request.Answers, cancellationToken);
            return new OkObjectResult(MapSubmit(result));
        }
        catch (Exception ex) when (MapSubmitException(ex) is { } mapped)
        {
            return mapped;
        }
    }

    private static ObjectResult? MapSubmitException(Exception exception) => exception switch
    {
        RepairFlowNotFoundException => new ObjectResult(
            CreateProblem(StatusCodes.Status410Gone, "Repair flow session has expired."))
        {
            StatusCode = StatusCodes.Status410Gone,
        },
        RepairFlowAccessDeniedException => new NotFoundObjectResult(
            CreateProblem(StatusCodes.Status404NotFound, "Repair flow not found.")),
        FlowOwnerLostException => FlowSubmitRouter.OwnerBusyProblem(),
        _ => null,
    };

    /// <summary>Abort an in-flight repair flow.</summary>
    [HttpPost("{flowId}/abort")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status410Gone)]
    public async Task<IActionResult> AbortRepairFlow(Guid id, string flowId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }
        try
        {
            if (await RefuseUnlessFlowBelongsAndMayActAsync(userId, id, flowId, cancellationToken) is { } refused)
            {
                return refused;
            }

            await repairFlowOrchestrator.AbortAsync(userId, flowId, cancellationToken);
            return NoContent();
        }
        catch (RepairFlowNotFoundException)
        {
            return StatusCode(StatusCodes.Status410Gone,
                CreateProblem(StatusCodes.Status410Gone, "Repair flow session already gone."));
        }
        catch (RepairFlowAccessDeniedException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repair flow not found."));
        }
    }

    private async Task<IActionResult?> RefuseUnlessFlowBelongsAndMayActAsync(
        Guid userId, Guid alertId, string flowId, CancellationToken cancellationToken)
    {
        var flowAlertId = await repairFlowOrchestrator.GetIssueIdAsync(userId, flowId, cancellationToken);
        if (flowAlertId != alertId)
        {
            throw new RepairFlowAccessDeniedException(flowId);
        }

        return await RefuseUnlessMayActAsync(alertId, goneIfMissing: true, cancellationToken);
    }

    private async Task<IActionResult?> RefuseUnlessMayActAsync(Guid alertId, bool goneIfMissing, CancellationToken cancellationToken)
    {
        var permissions = User.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal);
        return await RefuseUnlessMayActAsync(alerts, new AlertViewer(CurrentUserId, permissions, User), alertId, goneIfMissing, HttpContext, cancellationToken);
    }

    internal static async Task<ObjectResult?> RefuseUnlessMayActAsync(
        IAlertQuery alerts, AlertViewer viewer, Guid alertId, bool goneIfMissing, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var item = await alerts.GetAsync(viewer, alertId, cancellationToken);
        if (item is null)
        {
            return goneIfMissing
                ? new ObjectResult(CreateProblem(StatusCodes.Status410Gone, "Repair flow session has expired.")) { StatusCode = StatusCodes.Status410Gone }
                : new NotFoundObjectResult(CreateProblem(StatusCodes.Status404NotFound, "Alert not found."));
        }

        return AlertAccess.MayAct(item.Alert.Kind, viewer.PermissionCodes)
            ? null
            : ForbiddenFromPermission(new UnauthorizedAccessException($"alert {alertId}: the act permission of its kind is missing"), httpContext);
    }

    private static ConfigFlowStepDto StepToDto(ConfigFlowStep step) => new()
    {
        Id = step.Id,
        Title = step.Title,
        Description = step.Description,
        Mode = step.Mode.ToString(),
        Fields = step.Fields?.Select(f => f.ToResponse()).ToArray(),
        OAuthAuthorizationUrl = step.OAuthAuthorizationUrl,
        PollIntervalMs = step.PollIntervalMs,
        AllowBack = step.AllowBack,
        ClientValueKind = step.ClientValueKind,
        ClientValueHints = step.ClientValueHints,
    };

    private static RepairFlowSubmitResponse MapSubmit(RepairFlowSubmitResult result) => result switch
    {
        RepairFlowSubmitResult.NextStep next => new RepairFlowSubmitResponse { Step = StepToDto(next.Step) },
        RepairFlowSubmitResult.Done => new RepairFlowSubmitResponse { Done = true },
        RepairFlowSubmitResult.Retry retry => new RepairFlowSubmitResponse { Retry = true, Message = retry.Message },
        RepairFlowSubmitResult.Error error => new RepairFlowSubmitResponse { Error = true, Message = error.Message },
        RepairFlowSubmitResult.Poll poll => new RepairFlowSubmitResponse { Poll = true, PollIntervalMs = poll.IntervalMs, StepId = poll.StepId },
        _ => new RepairFlowSubmitResponse { Error = true, Message = "Unexpected result." },
    };
}
