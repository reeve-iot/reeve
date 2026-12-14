using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Controllers;

/// <summary>Endpoints for the per-instance options flow. Reuses <see cref="IConfigFlowOrchestrator"/>;
/// Finish updates the existing instance instead of creating a new one.</summary>
[ApiController]
[Route("api/plugins")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
public sealed class PluginOptionsFlowController(
    IConfigFlowOrchestrator orchestrator,
    FlowSubmitRouter submitRouter,
    IFlowStartPlacement startPlacement,
    IInstalledPluginTypeResolver typeResolver) : ReeveControllerBase
{
    /// <summary>Starts an options flow against an existing plugin instance. Returns the flow id and
    /// the first step to display.</summary>
    [HttpPost("{instanceId:guid}/options-flow/start")]
    [ProducesResponseType<ConfigFlowStartResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<ConfigFlowStartResponse>> Start(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }
        var placement = await startPlacement.ForInstanceTypeAsync(instanceId, cancellationToken);
        return PluginConfigFlowController.WithRetryAfter(Response, await submitRouter.StartAsync(
            FlowSubmitRouter.ConfigFlowStart,
            placement,
            new FlowStartEnvelope<ConfigFlowStartCall>(userId, ConfigFlowStartCall.Options(instanceId), FlowSubmitRouter.PatTokenIdOf(User)),
            FlowStartJsonContext.Config,
            FlowSubmitRouter.TypeStartWait(typeResolver.CatchUpTimeout),
            FlowSubmitRouter.StartNoAnswerText,
            ct => StartHereAsync(orchestrator, userId, instanceId, HttpContext, ct),
            cancellationToken));
    }

    internal static async Task<ObjectResult> StartHereAsync(
        IConfigFlowOrchestrator orchestrator, Guid userId, Guid instanceId, HttpContext httpContext, CancellationToken cancellationToken)
    {
        try
        {
            var (flowId, firstStep) = await orchestrator.StartOptionsFlowAsync(userId, instanceId, cancellationToken);
            return new OkObjectResult(new ConfigFlowStartResponse(flowId, StepToDto(firstStep)));
        }
        catch (PluginInstanceNotFoundException)
        {
            return new NotFoundObjectResult(CreateProblem(StatusCodes.Status404NotFound, "Plugin instance not found."));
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
