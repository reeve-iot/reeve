using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public static class DeviceSummaryPatch
{
    public static TypedDeviceSummaryResponse Apply(TypedDeviceSummaryResponse cached, DeviceStateChangedEvent e)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(e);

        if (SpokenByAnotherSource(cached.ActiveSourceId, e))
        {
            return cached;
        }

        return cached with
        {
            CanonicalState = e.CanonicalState ?? cached.CanonicalState,
            CapturedAtUtc = e.CapturedAtUtc,
            LastSeenAtUtc = e.LastSeenAtUtc,
            Freshness = e.Freshness,
            Silent = e.Silent ?? cached.Silent,
        };
    }

    public static bool SpokenByAnotherSource(Guid? activeSourceId, DeviceStateChangedEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);

        return activeSourceId is { } held && e.DeviceSourceId is { } spoken && held != spoken;
    }

    public static bool BringsBackWithoutValues(Guid? activeSourceId, DeviceAvailabilityChangedEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);

        return activeSourceId is null && string.Equals(e.Availability, "Online", StringComparison.Ordinal);
    }

    public static TypedDeviceSummaryResponse Apply(TypedDeviceSummaryResponse cached, DeviceAvailabilityChangedEvent e)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(e);

        return cached with
        {
            Availability = e.Availability,
            CapturedAtUtc = e.UpdatedAtUtc,
        };
    }

    public static TypedDeviceSummaryResponse Apply(TypedDeviceSummaryResponse cached, TypedDeviceDetailResponse read)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(read);

        return read.ToSummary(read.Silent) with
        {
            LastEvent = cached.LastEvent,
            LastRotation = cached.LastRotation,
        };
    }
}
