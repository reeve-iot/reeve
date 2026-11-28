using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices;
using Reeve.Domain.Permissions;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/devices/{id:guid}/model-events")]
[Authorize(Policy = PermissionCodes.DevicesView)]
public sealed class DeviceModelEventsController(IDeviceModelEventQuery query, IAuthorizationService authorizationService)
    : ReeveControllerBase
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 500;

    [HttpGet]
    [EndpointDescription("A device's model events within the retention period, newest first, with their stored deltas and renumber map. A removed device's events stay readable until retention.")]
    public async Task<ActionResult<IReadOnlyList<DeviceModelEventDto>>> Get(Guid id, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return Unauthorized();
        if (!await authorizationService.IsDeviceWithinPatScopeAsync(User, id, cancellationToken)) return NotFound();
        var access = await query.ReadDeviceAccessAsync(userId, id, cancellationToken);
        if (access == DeviceHistoryAccess.Hidden) return NotFound();
        if (access == DeviceHistoryAccess.Removed && !(await authorizationService.GetPermissionCodesAsync(userId, cancellationToken))
                .Contains(PermissionCodes.DevicesManage, StringComparer.OrdinalIgnoreCase)) return NotFound();
        var effectiveLimit = limit is > 0 ? Math.Min(limit.Value, MaxLimit) : DefaultLimit;
        var events = await query.ReadForDeviceAsync(id, effectiveLimit, cancellationToken);
        return Ok(events.Select(ToDto).ToArray());
    }

    internal static DeviceModelEventDto ToDto(DeviceModelEventRead read) => new(read.Event.Id, read.Event.DeviceId,
        read.Event.SourceId, read.Event.Origin, read.Event.Classification,
        read.Deltas.Select(delta => new DeviceModelDeltaDto(WireKind(delta.Kind), delta.Category.ToString(), delta.Key,
            delta.OldNumber, delta.NewNumber)).ToArray(),
        read.RenumberMap.OrderBy(entry => entry.Key.CapabilityKey, StringComparer.Ordinal).ThenBy(entry => entry.Key.OldNumber)
            .Select(entry => new DeviceModelRenumberDto(entry.Key.CapabilityKey, entry.Key.OldNumber, entry.Value)).ToArray(),
        read.Event.CreatedAtUtc);

    internal static string WireKind(DescriptorDeltaKind kind) => kind switch
    {
        DescriptorDeltaKind.ChannelAdded => DeviceModelDeltaKinds.ChannelAdded,
        DescriptorDeltaKind.ChannelRemoved => DeviceModelDeltaKinds.ChannelRemoved,
        DescriptorDeltaKind.ChannelRenumbered => DeviceModelDeltaKinds.ChannelRenumbered,
        DescriptorDeltaKind.ChannelIdentityChanged => DeviceModelDeltaKinds.ChannelIdentityChanged,
        DescriptorDeltaKind.ChannelLabelChanged => DeviceModelDeltaKinds.ChannelLabelChanged,
        DescriptorDeltaKind.ChannelControllabilityChanged => DeviceModelDeltaKinds.ChannelControllabilityChanged,
        DescriptorDeltaKind.CapabilityAdded => DeviceModelDeltaKinds.CapabilityAdded,
        DescriptorDeltaKind.CapabilityRemoved => DeviceModelDeltaKinds.CapabilityRemoved,
        DescriptorDeltaKind.CapabilityKindChanged => DeviceModelDeltaKinds.CapabilityKindChanged,
        DescriptorDeltaKind.CapabilityControllabilityChanged => DeviceModelDeltaKinds.CapabilityControllabilityChanged,
        DescriptorDeltaKind.CapabilityLabelChanged => DeviceModelDeltaKinds.CapabilityLabelChanged,
        DescriptorDeltaKind.ValueDomainChanged => DeviceModelDeltaKinds.ValueDomainChanged,
        DescriptorDeltaKind.OptionMetadataChanged => DeviceModelDeltaKinds.OptionMetadataChanged,
        DescriptorDeltaKind.CriticalityChanged => DeviceModelDeltaKinds.CriticalityChanged,
        DescriptorDeltaKind.DeviceTypeChanged => DeviceModelDeltaKinds.DeviceTypeChanged,
        DescriptorDeltaKind.DeviceTypeAssigned => DeviceModelDeltaKinds.DeviceTypeAssigned,
        DescriptorDeltaKind.OptionAdded => DeviceModelDeltaKinds.OptionAdded,
        DescriptorDeltaKind.OptionRemoved => DeviceModelDeltaKinds.OptionRemoved,
        DescriptorDeltaKind.AllowedTokensCleared => DeviceModelDeltaKinds.AllowedTokensCleared,
        DescriptorDeltaKind.AllowedTokensRestricted => DeviceModelDeltaKinds.AllowedTokensRestricted,
        _ => DeviceModelDeltaKinds.Unknown,
    };
}
