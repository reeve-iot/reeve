using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public static class DeviceSummaryPatch
{
    public static TypedDeviceSummaryResponse Apply(TypedDeviceSummaryResponse cached, DeviceStateChangedEvent e)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(e);

        return cached with
        {
            CanonicalState = e.CanonicalState ?? cached.CanonicalState,
            CapturedAtUtc = e.CapturedAtUtc,
            LastSeenAtUtc = e.LastSeenAtUtc,
            Freshness = e.Freshness,
            Silent = e.Silent ?? cached.Silent,
        };
    }

    public static TypedDeviceSummaryResponse Apply(TypedDeviceSummaryResponse cached, DeviceDefinitionChangedEvent e)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(e);

        return cached with
        {
            DeviceType = e.DeviceType,
            AvailabilityDescriptor = e.AvailabilityDescriptor,
        };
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

        if (read.CapturedAtUtc is { } readAt && cached.CapturedAtUtc is { } cachedAt && readAt < cachedAt)
        {
            return cached;
        }

        return cached with
        {
            Availability = read.Availability,
            CapturedAtUtc = read.CapturedAtUtc,
            LastSeenAtUtc = read.LastSeenAtUtc,
            Freshness = read.Freshness,
            IsControllable = read.IsControllable,
            EffectiveAccess = read.EffectiveAccess,
            AvailabilityDescriptor = read.AvailabilityDescriptor ?? cached.AvailabilityDescriptor,
            CanonicalState = read.CanonicalState,
        };
    }
}
