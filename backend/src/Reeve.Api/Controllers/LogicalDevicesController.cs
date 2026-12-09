using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Devices;
using Reeve.Application.Household;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Requests;

namespace Reeve.Api.Controllers;

/// <summary>Provides management and state control for logical devices.</summary>
[ApiController]
[Route("api/logical-devices")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class LogicalDevicesController(ILogicalDeviceService logicalDeviceService) : ReeveControllerBase
{
    private const string LogicalDeviceNotFoundMessage = "Logical device not found";

    private readonly ILogicalDeviceService logicalDeviceService = logicalDeviceService;

    /// <summary>Lists logical devices with filtering and pagination.</summary>
    [HttpGet]
    [ProducesResponseType<PagedResult<LogicalDeviceDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<LogicalDeviceDto>>> List(
        [FromQuery] Guid? roomId,
        [FromQuery] string? deviceType,
        [FromQuery] string? searchTerm,
        [FromQuery] int pageIndex = 0,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (pageIndex < 0) return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "PageIndex must be >= 0"));
        if (pageSize <= 0) return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "PageSize must be > 0"));

        var filter = new LogicalDeviceListFilter(roomId, deviceType, searchTerm, pageIndex, pageSize);
        return Ok(await logicalDeviceService.ListAsync(filter, cancellationToken));
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<LogicalDeviceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<LogicalDeviceDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.GetByIdAsync(id, cancellationToken));
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    /// <summary>What the plugins behind this device say removing it also does; an empty list when none has anything to say.</summary>
    [HttpGet("{id:guid}/removal-notices")]
    [ProducesResponseType<IReadOnlyList<SourceRemovalNoticeDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<SourceRemovalNoticeDto>>> GetRemovalNotices(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.GetRemovalNoticesAsync(id, cancellationToken));
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
    }

    /// <summary>Permanently removes a logical device. Also handles an orphaned device with zero sources
    /// (left after an integration is removed or a Matter node vanishes), not only live ones.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Remove(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.RemoveAsync(id, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceRemoveRejectedException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPost("{targetId:guid}/merge/{sourceLogicalDeviceId:guid}")]
    [ProducesResponseType<Guid>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<Guid>> Merge(Guid targetId, Guid sourceLogicalDeviceId, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.MergeAsync(targetId, sourceLogicalDeviceId, cancellationToken));
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceMergeRejectedException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPost("{id:guid}/sources/{sourceId:guid}/detach")]
    [ProducesResponseType<DetachedLogicalDeviceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DetachedLogicalDeviceDto>> DetachSource(Guid id, Guid sourceId, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.DetachSourceAsync(id, sourceId, cancellationToken));
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (DeviceSourceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Source not found"));
        }
        catch (LogicalDeviceDetachRejectedException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPost("{id:guid}/sources/{sourceId:guid}/promote")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PromotePrimary(Guid id, Guid sourceId, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.PromotePrimaryAsync(id, sourceId, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (DeviceSourceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Source not found"));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPut("{id:guid}/failover-policy")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetFailoverPolicy(Guid id, [FromBody] SetFailoverPolicyRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.SetFailoverPolicyAsync(id, request.Policy, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPut("{id:guid}/basic-tile")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SetBasicTilePreferences(Guid id, [FromBody] BasicTilePreferencesDto request, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.SetBasicTilePreferencesAsync(id, request, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
        catch (BasicTilePreferencesRejectedException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}/average-temperature-exclusion")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> SetAverageTemperatureExclusion(Guid id, [FromBody] SetAverageTemperatureExclusionRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.SetAverageTemperatureExclusionAsync(id, request.Exclude!.Value, cancellationToken);
            return NoContent();
        }
        catch (AverageTemperatureExclusionRejectedException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }

    [HttpPut("{id:guid}/source-priorities")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReorderPriorities(Guid id, [FromBody] ReorderPrioritiesRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.ReorderPrioritiesAsync(id, request.OrderedSourceIds, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
        catch (InvalidLogicalDeviceOperationException exception)
        {
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, exception.Message));
        }
    }

    [HttpPut("{id:guid}/name")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Rename(Guid id, [FromBody] RenameLogicalDeviceRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.RenameAsync(id, request.FriendlyName, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
    }

    [HttpPut("{id:guid}/room")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> AssignRoom(Guid id, [FromBody] AssignRoomRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await logicalDeviceService.AssignRoomAsync(id, request.RoomId, cancellationToken);
            return NoContent();
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
        catch (RoomNotFoundException)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Room not found"));
        }
    }

    [HttpGet("{id:guid}/active-source")]
    [ProducesResponseType<Guid?>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Guid?>> GetActiveSource(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await logicalDeviceService.GetActiveSourceAsync(id, cancellationToken));
        }
        catch (LogicalDeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, LogicalDeviceNotFoundMessage));
        }
        catch (LogicalDeviceForbiddenException)
        {
            return Forbid();
        }
    }
}
