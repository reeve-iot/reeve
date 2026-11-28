using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using Reeve.Contracts.Devices;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/model-findings")]
[Authorize(Policy = PermissionCodes.DevicesView)]
public sealed class ModelFindingsController(IDeviceModelFindingQuery query, IDeviceModelFindingVisibility visibility,
    IAuthorizationService authorizationService) : ReeveControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<DeviceModelFindingDto>>> Get([FromQuery] string objectType, [FromQuery] Guid objectId, CancellationToken cancellationToken)
    {
        if (objectType is not ("device" or "automation" or "scene" or "workflow" or "babymonitor" or "utility-meter") || objectId == Guid.Empty) return BadRequest();
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();
        if (!await visibility.CanSeeObjectAsync(userId, objectType, objectId, cancellationToken)) return NotFound();
        if (objectType == "device" && !await authorizationService.IsDeviceWithinPatScopeAsync(User, objectId, cancellationToken)) return NotFound();
        var items = await query.ReadForObjectAsync(objectType, objectId, cancellationToken);
        var visible = await visibility.FilterVisibleDevicesAsync(userId, items.Select(item => item.DeviceId).Distinct().ToArray(), cancellationToken);
        visible = await authorizationService.FilterDevicesWithinPatScopeAsync(User, visible.ToArray(), cancellationToken);
        items = items.Where(item => visible.Contains(item.DeviceId)).ToArray();
        return Ok(await ToDtosAsync(query, items, cancellationToken));
    }

    internal static async Task<IReadOnlyList<DeviceModelFindingDto>> ToDtosAsync(IDeviceModelFindingQuery query,
        IReadOnlyCollection<Reeve.Domain.Entities.DeviceModelFinding> items, CancellationToken cancellationToken)
    {
        var names = items.Count == 0 ? null : await query.ReadObjectNamesAsync(
            items.Select(item => new DeviceModelFindingObject(item.ObjectType, item.ObjectId)).Distinct().ToArray(), cancellationToken);
        return items.Select(item => new DeviceModelFindingDto(item.Id, item.DeviceId, item.ObjectType, item.ObjectId,
            item.Reference, item.Code, item.Message, item.Severity.ToString(), item.ModelEventId, item.CreatedAtUtc, item.ClearedAtUtc,
            names is not null && names.TryGetValue(new DeviceModelFindingObject(item.ObjectType, item.ObjectId), out var name) ? name : null)).ToArray();
    }
}
