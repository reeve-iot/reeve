using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Reeve.Api.Http;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/integrations")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[NoResponseCompression]
public sealed class IntegrationsController(
    IIntegrationService integrationService,
    IMatterBridgeIntegrationService matterBridgeIntegrationService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";

    private readonly IIntegrationService integrationService = integrationService;
    private readonly IMatterBridgeIntegrationService matterBridgeIntegrationService = matterBridgeIntegrationService;

    [HttpGet]
    public async Task<ActionResult<IntegrationsResponse>> GetIntegrations(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await integrationService.GetIntegrationsAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("oidc")]
    public async Task<ActionResult<OidcSettingsResponse>> UpdateOidc([FromBody] UpdateOidcSettingsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await integrationService.UpdateOidcAsync(userId, request, cancellationToken));
        }
        catch (IntegrationConfigurationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpGet("matter-bridge")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeStatusResponse>> GetMatterBridge(CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.GetStatusAsync(userId, cancellationToken));

    [HttpPut("matter-bridge")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeStatusResponse>> UpdateMatterBridge([FromBody] UpdateMatterBridgeConfigRequest request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.UpdateConfigAsync(userId, request, cancellationToken));

    [HttpGet("matter-bridge/identity")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeIdentityResponse>> GetMatterBridgeIdentity(CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.GetIdentityAsync(userId, cancellationToken));

    [HttpPut("matter-bridge/identity")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeIdentityResponse>> UpdateMatterBridgeIdentity([FromBody] UpdateMatterBridgeIdentityRequest request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.UpdateIdentityAsync(userId, request, cancellationToken));

    [HttpGet("matter-bridge/devices")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeDevicesResponse>> GetMatterBridgeDevices(CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.GetDevicesAsync(userId, cancellationToken));

    [HttpPut("matter-bridge/devices/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeExposableDevice>> UpdateMatterBridgeDeviceExposure(Guid id, [FromBody] UpdateMatterBridgeDeviceExposureRequest request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.SetDeviceExposureAsync(userId, id, request, cancellationToken));

    [HttpPut("matter-bridge/devices/{id:guid}/exported-name")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeExposableDevice>> UpdateMatterBridgeDeviceName(Guid id, [FromBody] UpdateMatterBridgeDeviceNameRequest request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.SetDeviceNameAsync(userId, id, request, cancellationToken));

    [HttpPut("matter-bridge/devices/{id:guid}/on-off-kind")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeExposableDevice>> UpdateMatterBridgeDeviceOnOffKind(Guid id, [FromBody] UpdateMatterBridgeDeviceOnOffKindRequest request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.SetDeviceOnOffKindAsync(userId, id, request, cancellationToken));

    [HttpGet("matter-bridge/scenes")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeScenesResponse>> GetMatterBridgeScenes(CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.GetScenesAsync(userId, cancellationToken));

    [HttpPut("matter-bridge/scenes/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    public Task<ActionResult<MatterBridgeExposableScene>> UpdateMatterBridgeSceneExposure(Guid id, [FromBody] UpdateMatterBridgeSceneExposureRequest request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.SetSceneExposureAsync(userId, id, request, cancellationToken));

    [HttpPost("matter-bridge/resync")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> ResyncMatterBridge(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await matterBridgeIntegrationService.ResyncExposureAsync(userId, cancellationToken);
            return Ok();
        }
        catch (MatterBridgeLinkBusyException exception)
        {
            return LinkBusy(exception);
        }
        catch (MatterBridgeCommandUnconfirmedException exception)
        {
            return Unconfirmed(exception);
        }
        catch (IntegrationConfigurationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("matter-bridge/commissioning/open")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<ActionResult<MatterBridgeCommissioningStateResponse?>> OpenMatterBridgeCommissioning([FromBody] OpenMatterBridgeCommissioningRequest? request, CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.OpenCommissioningWindowAsync(userId, cancellationToken));

    [HttpPost("matter-bridge/fabrics/{index:int}/remove")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<IActionResult> RemoveMatterBridgeFabric(int index, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await matterBridgeIntegrationService.RemoveFabricAsync(userId, index, cancellationToken);
            return Ok();
        }
        catch (MatterBridgeLinkBusyException exception)
        {
            return LinkBusy(exception);
        }
        catch (MatterBridgeCommandUnconfirmedException exception)
        {
            return Unconfirmed(exception);
        }
        catch (IntegrationConfigurationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("matter-bridge/commissioning/rotate")]
    [Authorize(Policy = AuthorizationPolicies.IntegrationsManage)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<ActionResult<MatterBridgeCommissioningStateResponse?>> RotateMatterBridgeCode(CancellationToken cancellationToken) =>
        RunMatterBridge(userId => matterBridgeIntegrationService.RotatePairingCodeAsync(userId, cancellationToken));

    private async Task<ActionResult<T>> RunMatterBridge<T>(Func<Guid, Task<T>> action)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await action(userId));
        }
        catch (MatterBridgeLinkBusyException exception)
        {
            return LinkBusy(exception);
        }
        catch (MatterBridgeCommandUnconfirmedException exception)
        {
            return Unconfirmed(exception);
        }
        catch (Reeve.Application.Scenes.SceneNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Scene not found"));
        }
        catch (IntegrationConfigurationException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    private ObjectResult LinkBusy(MatterBridgeLinkBusyException exception)
    {
        Response.Headers.RetryAfter = "1";
        return StatusCode(
            StatusCodes.Status503ServiceUnavailable,
            CreateProblemWithCode(StatusCodes.Status503ServiceUnavailable, MatterBridgeErrorCodes.LinkBusy, exception.Message));
    }

    private ObjectResult Unconfirmed(MatterBridgeCommandUnconfirmedException exception) =>
        StatusCode(
            StatusCodes.Status504GatewayTimeout,
            CreateProblemWithCode(StatusCodes.Status504GatewayTimeout, MatterBridgeErrorCodes.Unconfirmed, exception.Message));

    [HttpGet("health")]
    public async Task<ActionResult<IntegrationHealthResponse>> GetHealth(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await integrationService.GetHealthAsync(userId, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPost("{instanceId:guid}/test-notification")]
    public async Task<ActionResult<TestNotificationResponse>> TestNotification(Guid instanceId, [FromBody] TestNotificationRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await integrationService.TestNotificationAsync(userId, instanceId, request, cancellationToken));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
        catch (Reeve.Application.Plugins.PluginInstanceNotPoolHostException exception)
        {
            return BadRequest(CreateNotPoolHostProblem(StatusCodes.Status400BadRequest, exception));
        }
        catch (Reeve.Application.Plugins.PluginInstanceForwardRefusedException exception)
        {
            return BadRequest(CreateProblemWithCode(StatusCodes.Status400BadRequest, exception.ErrorCode, exception.Message));
        }
        catch (InvalidOperationException exception) when (!DatabaseContention.IsDatabaseFault(exception))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }
}
