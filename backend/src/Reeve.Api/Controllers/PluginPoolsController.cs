using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Http;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Grains;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/plugins/pools")]
[Authorize(Policy = AuthorizationPolicies.IntegrationsView)]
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
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<PluginPoolResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPoolResponse>> Deploy(
        [FromBody] PluginPoolDeployRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var deployed = await poolService.DeployAsync(CurrentUserId, request, cancellationToken);
            return StatusCode(StatusCodes.Status201Created, ToResponse(deployed));
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPatch("{id}")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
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
            await poolService.UpdateAsync(CurrentUserId, id, request.RequiredProcesses, request.Replicas, cancellationToken);
            return NoContent();
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPost("{id}/spread")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<PluginPoolSpreadResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPoolSpreadResponse>> Spread(string id, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(new PluginPoolSpreadResponse(await poolService.SpreadAsync(CurrentUserId, id, cancellationToken)));
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpPost("{id}/token")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RotateToken(string id, CancellationToken cancellationToken)
    {
        try
        {
            await poolService.RotateTokenAsync(CurrentUserId, id, cancellationToken);
            return NoContent();
        }
        catch (PluginPoolRefusedException exception)
        {
            return Refused(exception);
        }
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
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

    [HttpGet("{id}/details")]
    [NoResponseCompression]
    [ProducesResponseType<PluginPoolDetailsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PluginPoolDetailsResponse>> Details(string id, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(ToResponse(await poolService.GetDetailsAsync(CurrentUserId, id, cancellationToken)));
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

    /// <summary>What bringing every plugin pool to the manifest this build has would require, or 204 when the pools
    /// run it already. Reeve starts the update on its own when <c>automatic</c> is true.</summary>
    [HttpGet("update")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<PluginPoolsUpdatePreviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPoolsUpdatePreviewResponse>> PreviewPoolsUpdate(
        [FromServices] IWorkloadApplicationService applications, CancellationToken cancellationToken)
        => await applications.PreviewPluginPoolsUpdateAsync(cancellationToken) is { } preview
            ? Ok(preview)
            : NoContent();

    /// <summary>Starts updating every plugin pool together. The request is the operator's consent to what the preview
    /// listed for each pool, so it answers 409 when the pools or their requirements changed since.</summary>
    [HttpPost("update")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [Authorize(Policy = PermissionCodes.WorkloadsApprove)]
    [ProducesResponseType<PluginPoolsUpdateStartedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PluginPoolsUpdateStartedResponse>> UpdatePools(
        [FromBody] PluginPoolsUpdateRequest request,
        [FromServices] IWorkloadApplicationService applications,
        CancellationToken cancellationToken)
    {
        if (request.Pools.Select(pool => pool.ApplicationId).Distinct().Count() != request.Pools.Count)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Each pool's application is named once."));
        }

        var cohortId = await applications.UpdatePluginPoolsAsync(
            CurrentUserId,
            request.Pools.ToDictionary(pool => pool.ApplicationId, pool => pool.RequirementsFingerprint),
            cancellationToken);
        return StatusCode(StatusCodes.Status202Accepted, new PluginPoolsUpdateStartedResponse { CohortId = cohortId });
    }

    [HttpPost("{id}/default")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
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
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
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
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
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
            view.Id, view.Name, view.Connected, view.Since, view.Build,
            [.. view.Types.Select(ToResponse)],
            view.RequiredProcesses, view.IsDefault, view.ApplicationId, view.Replicas, view.ActiveReplicas, view.Python);

    private static PluginPoolTypeResponse ToResponse(PluginPoolTypeView type) =>
        new(
            type.PluginTypeId, type.DisplayName,
            [.. type.Instances.Select(instance => new PluginPoolInstanceResponse(
                instance.InstanceId, instance.Name, instance.Enabled, instance.RunningPoolId))],
            type.Python, type.PythonRefusal);

    private static PluginPoolDetailsResponse ToResponse(PluginPoolDetailsView view) =>
        new(
            ToResponse(view.Pool),
            view.Replicas is null ? null : [.. view.Replicas.Select(replica => new PluginPoolReplicaResponse(
                replica.Key, replica.HostName, replica.State, replica.Build, replica.StartedAt, replica.LastSeenAt))],
            [.. view.Instances.Select(instance => new PluginPoolDetailInstanceResponse(
                instance.InstanceId, instance.Name, instance.PluginTypeId, instance.Enabled, instance.State,
                instance.HealthStatus, instance.HealthMessage, instance.FaultCode, instance.FaultMessage, instance.ReplicaKey,
                instance.FailedStarts, instance.NextStartAt))],
            view.StatesReadable,
            view.PlacementReadable);

    private ObjectResult Refused(PluginPoolRefusedException exception)
    {
        var status = exception.Code switch
        {
            PoolRequestRefusals.PoolUnknownCode => StatusCodes.Status404NotFound,
            PoolRequestRefusals.PoolIdInvalidCode or PoolRequestRefusals.PoolNameInvalidCode
                or PoolRequestRefusals.RequiredProcessesInvalidCode or PoolRequestRefusals.ReplicasInvalidCode
                or PoolRequestRefusals.UpdateEmptyCode => StatusCodes.Status400BadRequest,
            PoolRequestRefusals.PoolExistsCode or PoolRequestRefusals.PoolHasTypesCode
                or PoolRequestRefusals.PoolDefaultChangedCode or PoolRequestRefusals.PoolNotDeployedCode
                or PoolRequestRefusals.PoolClusterBusyCode or PoolRequestRefusals.PoolDeleteTimedOutCode
                or PoolRequestRefusals.ReplicasUnsupportedCode or PoolRequestRefusals.PoolNotConnectedCode
                or PoolRequestRefusals.SpreadUnansweredCode or SpreadRefusals.TooFewReplicasCode
                or SpreadRefusals.MixedBuildsCode or SpreadRefusals.UnderWayCode => StatusCodes.Status409Conflict,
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
                or PoolAssignmentRefusals.PoolNotConnectedCode
                or PoolAssignmentRefusals.PoolNotAnsweringCode or PoolAssignmentRefusals.VerificationRefusedCode
                or PoolAssignmentRefusals.AssignmentChangedCode
                or PoolAssignmentRefusals.EgressProxyNotConfiguredCode or PoolAssignmentRefusals.PythonUnfitCode
                or FeatureManagedException.ErrorCode or CapabilitySwitchedOffException.ErrorCode => StatusCodes.Status409Conflict,
            _ => throw new InvalidOperationException($"The refusal code '{exception.Code}' has no status."),
        };
        return StatusCode(status, CreateProblemWithCode(status, exception.Code, exception.Message));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The files of the plugin type {PluginTypeId} cannot be read on this host, so its assignment to the pool {PoolId} was not made.")]
    private static partial void LogFilesUnreadable(ILogger logger, Exception exception, string pluginTypeId, string poolId);
}
