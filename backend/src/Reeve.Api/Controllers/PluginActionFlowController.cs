using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Controllers;

/// <summary>The per-instance ACTION flow: a config-flow variant scoped to a live instance that completes in
/// place. Only the START is new; later steps go through the standard config-flow endpoints.</summary>
[ApiController]
[Route("api/plugins")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
public sealed class PluginActionFlowController(
    IConfigFlowOrchestrator orchestrator,
    IFlowStartPlacement startPlacement,
    FlowSubmitRouter submitRouter) : ReeveControllerBase
{
    /// <summary>Start an action flow against a live plugin instance, returning the flow id and the first step
    /// in the same DTO the options-flow start returns.</summary>
    [HttpPost("{instanceId:guid}/actions/{actionId}/start")]
    [ProducesResponseType<ConfigFlowStartResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<ConfigFlowStartResponse>> Start(
        Guid instanceId, string actionId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }
        var placement = await startPlacement.ForRunningInstanceAsync(instanceId, cancellationToken);
        return await submitRouter.StartAsync(
            FlowSubmitRouter.ConfigFlowStart,
            placement,
            new FlowStartEnvelope<ConfigFlowStartCall>(userId, ConfigFlowStartCall.Action(instanceId, actionId), FlowSubmitRouter.PatTokenIdOf(User)),
            FlowStartJsonContext.Config,
            FlowSubmitRouter.PooledStartWait,
            FlowSubmitRouter.StartNoAnswerText,
            ct => StartHereAsync(orchestrator, userId, instanceId, actionId, HttpContext, ct),
            cancellationToken);
    }

    internal static async Task<ObjectResult> StartHereAsync(
        IConfigFlowOrchestrator orchestrator, Guid userId, Guid instanceId, string actionId, HttpContext httpContext, CancellationToken cancellationToken)
    {
        try
        {
            var (flowId, firstStep) = await orchestrator.StartActionFlowAsync(userId, instanceId, actionId, cancellationToken);
            return new OkObjectResult(new ConfigFlowStartResponse(flowId, StepToDto(firstStep)));
        }
        catch (PluginInstanceNotFoundException)
        {
            return new NotFoundObjectResult(CreateProblem(StatusCodes.Status404NotFound, "Plugin instance not found."));
        }
        catch (PluginInstanceForwardRefusedException ex)
        {
            return new BadRequestObjectResult(CreateProblemWithCode(StatusCodes.Status400BadRequest, ex.ErrorCode, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex, httpContext);
        }
        catch (Exception ex) when (PluginConfigFlowController.MapStartException(ex) is { } mapped)
        {
            return mapped;
        }
    }

    private static ConfigFlowStepDto StepToDto(ConfigFlowStep step) =>
        new ConfigFlowStepDto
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
}
