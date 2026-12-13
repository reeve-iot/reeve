using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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
public sealed class PluginActionFlowController(IConfigFlowOrchestrator orchestrator) : ReeveControllerBase
{
    /// <summary>Start an action flow against a live plugin instance, returning the flow id and the first step
    /// in the same DTO the options-flow start returns.</summary>
    [HttpPost("{instanceId:guid}/actions/{actionId}/start")]
    [ProducesResponseType<ConfigFlowStartResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ConfigFlowStartResponse>> Start(
        Guid instanceId, string actionId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }
        try
        {
            var (flowId, firstStep) = await orchestrator.StartActionFlowAsync(userId, instanceId, actionId, cancellationToken);
            return Ok(new ConfigFlowStartResponse(flowId, StepToDto(firstStep)));
        }
        catch (PluginInstanceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin instance not found."));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (PluginInstanceForwardRefusedException ex)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, ex.ErrorCode, ex.Message));
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
        catch (ConfigFlowCapExceededException)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests,
                CreateProblem(StatusCodes.Status429TooManyRequests,
                    "Too many active config flows. Please complete or cancel an existing flow before starting a new one."));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ForbiddenFromPermission(ex);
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
