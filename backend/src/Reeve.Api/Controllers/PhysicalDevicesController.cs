using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Devices;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

/// <summary>Physical devices, one resource per <c>DeviceSource</c>, addressed by source id — a
/// separate controller since <c>sources</c> can never match <c>DevicesController</c>'s <c>{id:guid}</c> route.</summary>
[ApiController]
[Route("api/devices/sources")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class PhysicalDevicesController(
    IPhysicalDeviceService physicalDeviceService,
    ISourceTargetedCommandDispatcher commandDispatcher,
    ILogicalDeviceService logicalDeviceService,
    IWorkloadObservationDiagnostics observationDiagnostics,
    IAuthorizationService authorizationService) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";
    private const string PhysicalDeviceNotFoundMessage = "Physical device not found";
    private const string AccessDeniedMessage = "Access denied";

    [HttpGet]
    [ProducesResponseType<IReadOnlyCollection<PhysicalDeviceSummaryResponse>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<PhysicalDeviceSummaryResponse>>> GetPhysicalDevices(CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        return Ok(await physicalDeviceService.GetPhysicalDevicesAsync(userId, cancellationToken));
    }

    [HttpGet("{sourceId:guid}")]
    [ProducesResponseType<PhysicalDeviceDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PhysicalDeviceDetailResponse>> GetPhysicalDevice(Guid sourceId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var detail = await physicalDeviceService.GetPhysicalDeviceAsync(userId, sourceId, cancellationToken);
            return Ok(await WithObservationAsync(detail, cancellationToken));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
    }

    /// <summary>What the plugin says removing this source also does, for the remove dialog; an empty list when it has nothing to say.
    /// 404 for a source the caller may not see, as for the detail.</summary>
    [HttpGet("{sourceId:guid}/removal-notices")]
    [ProducesResponseType<IReadOnlyList<SourceRemovalNoticeDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<SourceRemovalNoticeDto>>> GetRemovalNotices(Guid sourceId, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.GetSourceRemovalNoticesAsync(sourceId, cancellationToken));
        }
        catch (Exception exception) when (exception is DeviceSourceNotFoundException or LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
    }

    private async Task<PhysicalDeviceDetailResponse> WithObservationAsync(
        PhysicalDeviceDetailResponse detail, CancellationToken cancellationToken)
    {
        var allowed = await authorizationService.AuthorizeAsync(User, resource: null, PermissionCodes.IntegrationsManage);
        if (!allowed.Succeeded) return detail;
        return detail with
        {
            WorkloadObservation = await observationDiagnostics.GetForDeviceSourceAsync(detail.DeviceSourceId, cancellationToken),
        };
    }

    [HttpPost("{sourceId:guid}/canonical-commands")]
    [Authorize(Policy = PermissionCodes.DevicesControl)]
    [ProducesResponseType<DeviceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DeviceCommandResponse>> SendCanonicalCommand(Guid sourceId, [FromBody] CanonicalDeviceCommandRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var idempotencyKey = Request.Headers.TryGetValue("Idempotency-Key", out var ik) ? ik.FirstOrDefault() : null;
            return DeviceCommandResult(await commandDispatcher.SendCanonicalCommandToSourceAsync(userId, sourceId, request, idempotencyKey, cancellationToken));
        }
        catch (TypedCommandsNotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status422UnprocessableEntity, CreateProblem(StatusCodes.Status422UnprocessableEntity, exception.Message));
        }
        catch (InvalidDeviceCommandException exception)
        {
            return BadRequest(CreateCommandRefusalProblem(exception));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, AccessDeniedMessage));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPost("{sourceId:guid}/canonical-commands/by-value")]
    [Authorize(Policy = PermissionCodes.DevicesControl)]
    [ProducesResponseType<DeviceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DeviceCommandResponse>> SendCanonicalCommandByValue(Guid sourceId, [FromBody] CanonicalCommandByValueRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var idempotencyKey = Request.Headers.TryGetValue("Idempotency-Key", out var ik) ? ik.FirstOrDefault() : null;
            return DeviceCommandResult(await commandDispatcher.SendCanonicalCommandFromValuesToSourceAsync(userId, sourceId, request.Values, idempotencyKey, cancellationToken));
        }
        catch (TypedCommandsNotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status422UnprocessableEntity, CreateProblem(StatusCodes.Status422UnprocessableEntity, exception.Message));
        }
        catch (InvalidDeviceCommandException exception)
        {
            return BadRequest(CreateCommandRefusalProblem(exception));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, AccessDeniedMessage));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPost("{sourceId:guid}/raw-properties")]
    [Authorize(Policy = PermissionCodes.DevicesControl)]
    [ProducesResponseType<DeviceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DeviceCommandResponse>> SetRawProperties(Guid sourceId, [FromBody] RawPropertyWriteRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var idempotencyKey = Request.Headers.TryGetValue("Idempotency-Key", out var ik) ? ik.FirstOrDefault() : null;
            return DeviceCommandResult(await commandDispatcher.SetRawPropertiesOnSourceAsync(userId, sourceId, request.Properties, idempotencyKey, cancellationToken));
        }
        catch (InvalidDeviceCommandException exception)
        {
            return BadRequest(CreateCommandRefusalProblem(exception));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, AccessDeniedMessage));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPut("{sourceId:guid}/name")]
    [Authorize(Policy = PermissionCodes.DevicesManage)]
    [ProducesResponseType<PhysicalDeviceDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PhysicalDeviceDetailResponse>> Rename(Guid sourceId, [FromBody] RenamePhysicalDeviceRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        if (request.FriendlyName is { Length: > 200 })
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Name must be 200 characters or fewer."));
        }

        try
        {
            await logicalDeviceService.RenameSourceAsync(sourceId, request.FriendlyName, cancellationToken);
            var detail = await physicalDeviceService.GetPhysicalDeviceAsync(userId, sourceId, cancellationToken);
            return Ok(await WithObservationAsync(detail, cancellationToken));
        }
        catch (DeviceSourceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, AccessDeniedMessage));
        }
    }

    [HttpPut("{sourceId:guid}/channel-names")]
    [Authorize(Policy = PermissionCodes.DevicesManage)]
    [ProducesResponseType<PhysicalDeviceDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PhysicalDeviceDetailResponse>> RenameChannels(Guid sourceId, [FromBody] RenamePhysicalChannelsRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            await logicalDeviceService.RenameSourceChannelsAsync(sourceId, request.ChannelFriendlyNames, cancellationToken);
            var detail = await physicalDeviceService.GetPhysicalDeviceAsync(userId, sourceId, cancellationToken);
            return Ok(await WithObservationAsync(detail, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (DeviceSourceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, AccessDeniedMessage));
        }
    }

    [HttpDelete("{sourceId:guid}")]
    [Authorize(Policy = PermissionCodes.DevicesManage)]
    [ProducesResponseType<RemovePhysicalDeviceResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RemovePhysicalDeviceResponse>> Remove(Guid sourceId, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.RemoveSourceAsync(sourceId, cancellationToken));
        }
        catch (DeviceSourceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, PhysicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, AccessDeniedMessage));
        }
        catch (LogicalDeviceRemoveRejectedException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
    }
}
