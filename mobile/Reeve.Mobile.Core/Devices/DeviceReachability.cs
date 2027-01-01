using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public static class DeviceReachability
{
    public static bool IsUnreachable(TypedDeviceSummaryResponse device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (ReportsOffline(device) || device.Silent)
        {
            return true;
        }

        if (DeviceCategories.Of(device.DeviceType) is DeviceCategory.Camera or DeviceCategory.SceneController)
        {
            return false;
        }

        return device.AvailabilityDescriptor is not { Capabilities.Count: > 0 } || device.CanonicalState is null;
    }

    public static bool ReportsOffline(TypedDeviceSummaryResponse device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var availability = device.Availability?.Trim();
        return string.Equals(availability, "offline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(availability, "orphaned", StringComparison.OrdinalIgnoreCase);
    }

    public static CapabilityAvailabilityDescriptor? ControllableDescriptor(TypedDeviceDetailResponse detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return detail.CanonicalState is null && ReportsOffline(detail.ToSummary()) ? null : detail.AvailabilityDescriptor;
    }

    public static DateTimeOffset? LastObservedAt(TypedDeviceSummaryResponse device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return (device.LastSeenAtUtc, device.CapturedAtUtc) switch
        {
            ({ } seen, { } captured) => seen > captured ? seen : captured,
            ({ } seen, null) => seen,
            (null, { } captured) => captured,
            _ => null,
        };
    }
}
