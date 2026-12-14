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

/// <summary>Endpoints for multi-step plugin config flows. All endpoints require the
/// <c>integrations.manage</c> permission.</summary>
[ApiController]
[Route("api/plugins/config-flow")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
public sealed class PluginConfigFlowController(
    IConfigFlowOrchestrator orchestrator,
    FlowSubmitRouter submitRouter,
    IFlowStartPlacement startPlacement,
    IInstalledPluginTypeResolver typeResolver) : ReeveControllerBase
{
    /// <summary>Starts a config flow for the plugin type, returning the flow id and first step.</summary>
    [HttpPost("start")]
    [ProducesResponseType<ConfigFlowStartResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<ConfigFlowStartResponse>> Start(
        [FromBody] ConfigFlowStartRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }

        var placement = await startPlacement.ForTypeAsync(request.PluginTypeId, cancellationToken);
        return WithRetryAfter(Response, await submitRouter.StartAsync(
            FlowSubmitRouter.ConfigFlowStart,
            placement,
            new FlowStartEnvelope<ConfigFlowStartCall>(userId, ConfigFlowStartCall.Configuration(request.PluginTypeId), FlowSubmitRouter.PatTokenIdOf(User)),
            FlowStartJsonContext.Config,
            FlowSubmitRouter.TypeStartWait(typeResolver.CatchUpTimeout),
            FlowSubmitRouter.StartNoAnswerText,
            ct => StartHereAsync(orchestrator, userId, request.PluginTypeId, ct),
            cancellationToken));
    }

    internal static async Task<ObjectResult> StartHereAsync(
        IConfigFlowOrchestrator orchestrator, Guid userId, string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            var (flowId, firstStep) = await orchestrator.StartAsync(userId, pluginTypeId, cancellationToken);
            return new OkObjectResult(new ConfigFlowStartResponse(flowId, StepToDto(firstStep)));
        }
        catch (Exception ex) when (MapStartException(ex) is { } mapped)
        {
            return mapped;
        }
    }

    internal static ObjectResult? MapStartException(Exception exception) => exception switch
    {
        PluginTypeNotLoadedException ex => TypeNotLoadedProblem(ex),
        ArgumentException ex => new BadRequestObjectResult(CreateProblem(StatusCodes.Status400BadRequest, ex.Message)),
        InvalidOperationException ex when !DatabaseContention.IsDatabaseFault(ex) =>
            new BadRequestObjectResult(CreateProblem(StatusCodes.Status400BadRequest, ex.Message)),
        ConfigFlowCapExceededException => CapExceededProblem(),
        _ => null,
    };

    internal static ObjectResult CapExceededProblem() =>
        new(CreateProblem(StatusCodes.Status429TooManyRequests,
            "Too many active config flows. Please complete or cancel an existing flow before starting a new one."))
        {
            StatusCode = StatusCodes.Status429TooManyRequests,
        };

    internal static ActionResult WithRetryAfter(HttpResponse response, ActionResult result)
    {
        if (result is TypeNotLoadedResult)
            response.Headers.RetryAfter = PluginsController.PluginTypeNotLoadedRetryAfterSeconds;
        return result;
    }

    /// <summary>Submits answers for the current step; returns the next step, done/retry/error, or a poll instruction.
    /// Runs on the process that owns the flow, wherever the request arrives.</summary>
    [HttpPost("{flowId}/submit")]
    [ProducesResponseType<ConfigFlowSubmitResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status410Gone)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> Submit(
        string flowId,
        [FromBody] ConfigFlowSubmitRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }

        FlowPlacement placement;
        try
        {
            placement = await orchestrator.GetPlacementAsync(userId, flowId, cancellationToken);
        }
        catch (Exception ex) when (MapSubmitException(ex) is { } mapped)
        {
            return mapped;
        }

        try
        {
            return await submitRouter.SubmitAsync(
                FlowSubmitRouter.ConfigFlowSubmit,
                placement,
                new FlowSubmitEnvelope<ConfigFlowSubmitRequest>(userId, flowId, request, FlowSubmitRouter.PatTokenIdOf(User)),
                (from, ct) => orchestrator.TryAdoptAsync(flowId, from, ct),
                ct => SubmitHereAsync(orchestrator, userId, flowId, request, ct),
                cancellationToken);
        }
        catch (PluginTypeNotLoadedException ex)
        {
            return TypeNotLoaded(Response, ex);
        }
    }

    internal static async Task<ObjectResult> SubmitHereAsync(
        IConfigFlowOrchestrator orchestrator,
        Guid userId,
        string flowId,
        ConfigFlowSubmitRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await orchestrator.SubmitAsync(userId, flowId, request.StepId, request.Answers, cancellationToken);
            return new OkObjectResult(MapSubmitResult(result));
        }
        catch (Exception ex) when (MapSubmitException(ex) is { } mapped)
        {
            return mapped;
        }
    }

    private static ObjectResult? MapSubmitException(Exception exception)
    {
        switch (exception)
        {
            case ConfigFlowNotFoundException:
                return new ObjectResult(CreateExpiredProblem(
                    "The config flow session has expired or was aborted. Please start a new flow."))
                {
                    StatusCode = StatusCodes.Status410Gone,
                };
            case ConfigFlowAccessDeniedException:
                return new NotFoundObjectResult(CreateProblem(StatusCodes.Status404NotFound, "Config flow not found."));
            case ConfigFlowBackNotAllowedException ex:
            {
                var problem = CreateProblem(StatusCodes.Status400BadRequest, ex.Message);
                problem.Extensions["errorCode"] = ConfigFlowBackNotAllowedException.ErrorCode;
                problem.Extensions["stepId"] = ex.StepId;
                return new BadRequestObjectResult(problem);
            }
            case FlowOwnerLostException:
                return FlowSubmitRouter.OwnerBusyProblem();
            case PluginTypeNotLoadedException ex:
                return TypeNotLoadedProblem(ex);
            default:
                return null;
        }
    }

    internal static ObjectResult TypeNotLoaded(HttpResponse response, PluginTypeNotLoadedException exception)
    {
        response.Headers.RetryAfter = PluginsController.PluginTypeNotLoadedRetryAfterSeconds;
        return TypeNotLoadedProblem(exception);
    }

    internal static ObjectResult TypeNotLoadedProblem(PluginTypeNotLoadedException exception)
    {
        var problem = CreateProblemWithCode(
            StatusCodes.Status503ServiceUnavailable, ConfigFlowErrorCodes.PluginTypeNotLoaded, exception.Message);
        return new TypeNotLoadedResult(problem);
    }

    internal sealed class TypeNotLoadedResult : ObjectResult
    {
        public TypeNotLoadedResult(ProblemDetails problem)
            : base(problem) => StatusCode = StatusCodes.Status503ServiceUnavailable;
    }

    /// <summary>Aborts a config flow. Subsequent submits with the same flow id return 410 Gone.</summary>
    [HttpPost("{flowId}/abort")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status410Gone)]
    public async Task<IActionResult> Abort(string flowId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));
        }

        try
        {
            await orchestrator.AbortAsync(userId, flowId, cancellationToken);
            return NoContent();
        }
        catch (ConfigFlowNotFoundException)
        {
            return StatusCode(StatusCodes.Status410Gone,
                CreateExpiredProblem(
                    "The config flow session has already expired or been aborted."));
        }
        catch (ConfigFlowAccessDeniedException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Config flow not found."));
        }
    }

    private static ProblemDetails CreateExpiredProblem(string detail)
    {
        var problem = CreateProblem(StatusCodes.Status410Gone, detail);
        problem.Extensions[ConfigFlowErrorCodes.ErrorCodeExtensionKey] = ConfigFlowErrorCodes.ConfigFlowExpired;
        return problem;
    }

    internal static ConfigFlowStepDto StepToDto(ConfigFlowStep step) =>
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

    private static ConfigFlowSubmitResponse MapSubmitResult(ConfigFlowSubmitResult result) =>
        result switch
        {
            ConfigFlowSubmitResult.NextStep next => new ConfigFlowSubmitResponse
            {
                Step = StepToDto(next.Step),
            },
            ConfigFlowSubmitResult.Done done => new ConfigFlowSubmitResponse
            {
                Done = true,
                PluginInstanceId = done.PluginInstanceId,
                ActionResult = done.ActionResult,
            },
            ConfigFlowSubmitResult.Retry retry => new ConfigFlowSubmitResponse
            {
                Retry = true,
                Message = retry.Message,
            },
            ConfigFlowSubmitResult.Error error => new ConfigFlowSubmitResponse
            {
                Error = true,
                Message = error.Message,
            },
            ConfigFlowSubmitResult.Poll poll => new ConfigFlowSubmitResponse
            {
                Poll = true,
                PollIntervalMs = poll.IntervalMs,
                StepId = poll.StepId,
            },
            _ => new ConfigFlowSubmitResponse { Error = true, Message = "Unexpected result." },
        };
}
