using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public static class DeviceDetailProjection
{
    public static TypedDeviceSummaryResponse ToSummary(this TypedDeviceDetailResponse detail, bool silent = false)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return new TypedDeviceSummaryResponse(
            Id: detail.Id,
            SourceId: detail.SourceId,
            FriendlyName: detail.FriendlyName,
            DeviceType: detail.DeviceType,
            Availability: detail.Availability,
            RoomId: detail.RoomId,
            RoomName: detail.RoomName,
            CategoryId: detail.CategoryId,
            CategoryKey: detail.CategoryKey,
            CategoryName: detail.CategoryName,
            CapturedAtUtc: detail.CapturedAtUtc,
            LastSeenAtUtc: detail.LastSeenAtUtc,
            Freshness: detail.Freshness,
            IsControllable: detail.IsControllable,
            EffectiveAccess: detail.EffectiveAccess,
            UnmappedProperties: detail.UnmappedProperties,
            Capabilities: detail.Capabilities,
            AvailabilityDescriptor: detail.AvailabilityDescriptor,
            CanonicalState: detail.CanonicalState,
            PluginTypeId: detail.PluginTypeId,
            PluginDisplayName: detail.PluginDisplayName)
        {
            Silent = silent,
            ActiveSourceId = detail.ActiveSourceId,
            BasicTilePreferences = detail.BasicTilePreferences,
            ExcludeFromAverageTemperature = detail.ExcludeFromAverageTemperature,
            LocationSubject = detail.LocationSubject,
            RetiredAtUtc = detail.RetiredAtUtc,
            ReplacedByDeviceId = detail.ReplacedByDeviceId,
            ReplacedByFriendlyName = detail.ReplacedByFriendlyName,
            ReplacementRemoved = detail.ReplacementRemoved,
        };
    }
}
