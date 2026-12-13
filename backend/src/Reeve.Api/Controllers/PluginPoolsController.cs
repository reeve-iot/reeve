using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Http;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/plugins/pools")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
public sealed partial class PluginPoolsController(
    IPluginPoolService poolService, ILogger<PluginPoolsController> logger) : ReeveControllerBase
{
    private readonly IPluginPoolService poolService = poolService;
    private readonly ILogger<PluginPoolsController> logger = logger;

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<PluginPoolResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IReadOnlyList<PluginPoolResponse>>> List(CancellationToken cancellationToken)
    {
        try
        {
            var pools = await poolService.ListAsync(CurrentUserId, cancellationToken);
            return Ok(pools.Select(ToResponse).ToList());
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPost]
    [NoResponseCompression]
    [ProducesResponseType<PluginPoolCreatedResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPoolCreatedResponse>> Create(
        [FromBody] PluginPoolCreateRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var created = await poolService.CreateAsync(CurrentUserId, request.Id, request.Name, request.RequiredProcesses, cancellationToken: cancellationToken);
            return StatusCode(StatusCodes.Status201Created, new PluginPoolCreatedResponse(ToResponse(created.Pool), created.Token));
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPatch("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(
        string id, [FromBody] PluginPoolUpdateRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await poolService.UpdateAsync(CurrentUserId, id, request.RequiredProcesses, cancellationToken);
            return NoContent();
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPost("{id}/token")]
    [NoResponseCompression]
    [ProducesResponseType<PluginPoolTokenResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPoolTokenResponse>> RotateToken(string id, CancellationToken cancellationToken)
    {
        try
        {
            var token = await poolService.RotateTokenAsync(CurrentUserId, id, cancellationToken);
            return Ok(new PluginPoolTokenResponse(token));
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        try
        {
            await poolService.DeleteAsync(CurrentUserId, id, cancellationToken);
            return NoContent();
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpGet("unplaced")]
    [ProducesResponseType<IReadOnlyList<PluginPoolTypeResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<PluginPoolTypeResponse>>> ListUnplaced(CancellationToken cancellationToken)
    {
        var types = await poolService.ListUnplacedAsync(CurrentUserId, cancellationToken);
        return Ok(types.Select(ToResponse).ToList());
    }

    [HttpPost("{id}/default")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetDefault(string id, CancellationToken cancellationToken)
    {
        try
        {
            await poolService.SetDefaultAsync(CurrentUserId, id, cancellationToken);
            return NoContent();
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpDelete("{id}/default")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ClearDefault(string id, CancellationToken cancellationToken)
    {
        try
        {
            await poolService.ClearDefaultAsync(CurrentUserId, id, cancellationToken);
            return NoContent();
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPut("{id}/types/{pluginTypeId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> Assign(string id, string pluginTypeId, CancellationToken cancellationToken)
    {
        try
        {
            await poolService.AssignAsync(CurrentUserId, pluginTypeId, id, cancellationToken: cancellationToken);
            return NoContent();
        }
        catch (PoolAssignmentRefusedException exception)
        {
            return AssignmentRefused(exception);
        }
        catch (PluginTypeNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Plugin type not found"));
        }
        catch (PluginFilesUnreadableException exception)
        {
            LogFilesUnreadable(logger, exception, pluginTypeId, id);
            return StatusCode(
                StatusCodes.Status409Conflict,
                CreateProblemWithCode(
                    StatusCodes.Status409Conflict, PluginFilesUnreadableException.Code, exception.Message));
        }
    }

    private static PluginPoolResponse ToResponse(PluginPoolView view) =>
        new(
            view.Id, view.Name, view.ConnectsFromOutside, view.Connected, view.Since, view.ReplicaId, view.Build,
            [.. view.Types.Select(ToResponse)],
            view.RequiredProcesses, view.HostReplicaId, view.IsDefault);

    private static PluginPoolTypeResponse ToResponse(PluginPoolTypeView type) =>
        new(
            type.PluginTypeId, type.DisplayName,
            [.. type.Instances.Select(instance => new PluginPoolInstanceResponse(
                instance.InstanceId, instance.Name, instance.Enabled, instance.RunningPoolId, instance.MoveRefusal))]);

    private ObjectResult Refused(PluginPoolRefusedException exception)
    {
        var status = exception.Code switch
        {
            PoolRequestRefusals.PoolUnknownCode => StatusCodes.Status404NotFound,
            PoolRequestRefusals.PoolIdInvalidCode or PoolRequestRefusals.PoolNameInvalidCode
                or PoolRequestRefusals.RequiredProcessesInvalidCode => StatusCodes.Status400BadRequest,
            PoolRequestRefusals.PoolExistsCode or PoolRequestRefusals.PoolHasTypesCode
                or PoolRequestRefusals.PoolDefaultChangedCode => StatusCodes.Status409Conflict,
            PoolRequestRefusals.PoolHostsUnreadableCode => StatusCodes.Status503ServiceUnavailable,
            _ => throw new InvalidOperationException($"The refusal code '{exception.Code}' has no status."),
        };
        return StatusCode(status, CreateProblemWithCode(status, exception.Code, exception.Message));
    }

    private ObjectResult AssignmentRefused(PoolAssignmentRefusedException exception)
    {
        var status = exception.Code switch
        {
            PoolAssignmentRefusals.PoolUnknownCode => StatusCodes.Status404NotFound,
            PoolAssignmentRefusals.TypeNotOfferedCode or PoolAssignmentRefusals.TypeNotPooledCode
                or PoolAssignmentRefusals.PoolNotConnectedCode or PoolAssignmentRefusals.NotPoolHostCode
                or PoolAssignmentRefusals.PoolNotAnsweringCode or PoolAssignmentRefusals.VerificationRefusedCode
                or PoolAssignmentRefusals.AssignmentChangedCode or PoolAssignmentRefusals.PoolInGraceCode
                or PoolAssignmentRefusals.EgressProxyNotConfiguredCode or FeatureManagedException.ErrorCode
                or CapabilitySwitchedOffException.ErrorCode => StatusCodes.Status409Conflict,
            PoolAssignmentRefusals.AssignmentUnconfirmedCode => StatusCodes.Status504GatewayTimeout,
            _ when PoolAssignmentRefusals.IsForwardRefusal(exception.Code) => StatusCodes.Status503ServiceUnavailable,
            _ => throw new InvalidOperationException($"The refusal code '{exception.Code}' has no status."),
        };
        return StatusCode(status, CreateProblemWithCode(status, exception.Code, exception.Message));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The files of the plugin type {PluginTypeId} cannot be read on this host, so its assignment to the pool {PoolId} was not made.")]
    private static partial void LogFilesUnreadable(ILogger logger, Exception exception, string pluginTypeId, string poolId);
}
