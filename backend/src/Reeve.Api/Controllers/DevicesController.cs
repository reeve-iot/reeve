using Microsoft.AspNetCore.Authorization;
using System.ComponentModel;
using Microsoft.AspNetCore.Mvc;
using Reeve.PluginAbstractions.Devices;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices;
using Reeve.Application.Household;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Api.Http;
using Reeve.Domain.Permissions;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/devices")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DevicesController(IDeviceService deviceService, IHouseholdService householdService, LeanDeviceListWriter listWriter, IDeviceModelFindingQuery findingQuery, IDeviceModelFindingVisibility findingVisibility) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token";
    private const string DeviceNotFoundKey = "device.not-found";
    private const string DeviceNotFoundMessage = "Device not found";

    private readonly IDeviceService deviceService = deviceService;
    private readonly IHouseholdService householdService = householdService;

    [HttpGet("{id:guid}/model-findings")]
    [Authorize(Policy = PermissionCodes.DevicesView)]
    public async Task<ActionResult<IReadOnlyList<DeviceModelFindingDto>>> GetModelFindings(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        try { await deviceService.EnsureDeviceViewableAsync(userId, id, cancellationToken); }
        catch (DeviceNotFoundException) { return NotFound(); }
        var items = await findingQuery.ReadForDeviceAsync(id, cancellationToken);
        var visibleObjects = new HashSet<(string Type, Guid Id)>();
        foreach (var item in items.Select(item => (item.ObjectType, item.ObjectId)).Distinct())
            if (await findingVisibility.CanSeeObjectAsync(userId, item.ObjectType, item.ObjectId, cancellationToken))
                visibleObjects.Add(item);
        items = items.Where(item => visibleObjects.Contains((item.ObjectType, item.ObjectId))).ToArray();
        return Ok(await ModelFindingsController.ToDtosAsync(findingQuery, items, cancellationToken));
    }

    private const string HistoryDescription =
        "State events and telemetry of the device within the range. includeTelemetry=false leaves telemetry empty; "
        + "it is true when omitted.";
    private const string ListDescription = "Every logical device the caller may view, at list weight.";
    private const string ViewDescription =
        "Omitted or 'full': every summary member, nulls written. 'lean': capabilities and every null member omitted, "
        + "unmappedProperties empty; read those from the device detail.";
    private const string LeanItemDescription =
        "The devices. A lean item (view=lean) omits capabilities and null members, which a client reads as null or "
        + "their declared default; a null canonicalState entry is still written.";

    [HttpGet]
    [EndpointDescription(ListDescription)]
    [ProducesResponseType<IReadOnlyCollection<TypedDeviceSummaryResponse>>(StatusCodes.Status200OK, Description = LeanItemDescription)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, Description = "The view is neither 'full' nor 'lean'.")]
    public async Task<ActionResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>> GetDevices(
        [FromQuery, Description(ViewDescription)] string? view,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        if (!LeanDeviceListWriter.TryParseView(view, out var lean))
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "view must be 'full' or 'lean'."));
        }

        var devices = await deviceService.GetTypedDevicesAsync(userId, cancellationToken);
        return lean ? listWriter.Write(devices) : Ok(devices);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<TypedDeviceDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TypedDeviceDetailResponse>> GetDevice(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            var device = await deviceService.GetTypedDeviceAsync(userId, id, cancellationToken);
            return Ok(device);
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpGet("bulk")]
    [ProducesResponseType<IReadOnlyCollection<TypedDeviceDetailResponse>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<IReadOnlyCollection<TypedDeviceDetailResponse>>> GetDevicesBulk(
        [FromQuery] Guid[] ids,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        if (ids.Length == 0)
        {
            return Ok(Array.Empty<TypedDeviceDetailResponse>());
        }

        const int MaxBulkIds = 100;
        if (ids.Length > MaxBulkIds)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"Too many ids: maximum is {MaxBulkIds}."));
        }

        var devices = await deviceService.GetTypedDevicesBulkAsync(userId, ids, cancellationToken);
        return Ok(devices);
    }

    [HttpGet("{id:guid}/history")]
    [EndpointDescription(HistoryDescription)]
    [ProducesResponseType<DeviceHistoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceHistoryResponse>> GetHistory(Guid id, [FromQuery] DeviceHistoryQuery query, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        if (query.FromUtc.HasValue && query.ToUtc.HasValue && query.FromUtc > query.ToUtc)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "FromUtc must be before ToUtc."));
        }

        try
        {
            var history = await deviceService.GetDeviceHistoryAsync(userId, id, query, cancellationToken);
            return Ok(history);
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPost("{id:guid}/canonical-commands")]
    [Authorize(Policy = PermissionCodes.DevicesControl)]
    [ProducesResponseType<DeviceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DeviceCommandResponse>> SendCanonicalCommand(
        Guid id,
        [FromBody] CanonicalDeviceCommandRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return await AcceptedAction.RunAsync(HttpContext, async limit =>
                DeviceCommandResult(await deviceService.SendCanonicalCommandAsync(userId, id, request, limit)));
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
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "Access denied"));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPost("{id:guid}/canonical-commands/by-value")]
    [Authorize(Policy = PermissionCodes.DevicesControl)]
    [ProducesResponseType<DeviceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DeviceCommandResponse>> SendCanonicalCommandByValue(
        Guid id,
        [FromBody] CanonicalCommandByValueRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return await AcceptedAction.RunAsync(HttpContext, async limit =>
                DeviceCommandResult(await deviceService.SendCanonicalCommandFromValuesAsync(userId, id, request.Values, limit)));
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
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "Access denied"));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPost("{id:guid}/raw-properties")]
    [Authorize(Policy = PermissionCodes.DevicesControl)]
    [ProducesResponseType<DeviceCommandResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public async Task<ActionResult<DeviceCommandResponse>> SetRawProperties(
        Guid id,
        [FromBody] RawPropertyWriteRequest request)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return await AcceptedAction.RunAsync(HttpContext, async limit =>
                DeviceCommandResult(await deviceService.SetRawPropertiesAsync(userId, id, request.Properties, limit)));
        }
        catch (InvalidDeviceCommandException exception)
        {
            return BadRequest(CreateCommandRefusalProblem(exception));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "Access denied"));
        }
        catch (DeviceCommandTimeoutException exception)
        {
            return DeviceTimeoutResult(exception);
        }
    }

    [HttpPut("{id:guid}/assignment")]
    [ProducesResponseType<DeviceAssignmentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceAssignmentResponse>> UpdateAssignment(Guid id, [FromBody] UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await householdService.UpdateDeviceAssignmentAsync(userId, id, request, cancellationToken));
        }
        catch (RoomNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Room not found"));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }

    [HttpPut("{id:guid}/metadata")]
    [ProducesResponseType<DeviceMetadataResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceMetadataResponse>> UpdateMetadata(Guid id, [FromBody] UpdateDeviceMetadataRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        }

        try
        {
            return Ok(await householdService.UpdateDeviceMetadataAsync(userId, id, request, cancellationToken));
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblemWithCode(StatusCodes.Status404NotFound, DeviceNotFoundKey, DeviceNotFoundMessage));
        }
        catch (UnauthorizedAccessException exception)
        {
            return ForbiddenFromPermission(exception);
        }
    }
}
