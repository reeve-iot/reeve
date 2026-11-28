using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices;

public static class DeviceCommandTargetCodes
{
    public static string? Decide(
        CapabilityAvailabilityDescriptor? commanded,
        IReadOnlyList<CapabilityAvailabilityDescriptor?> otherSources,
        string key,
        Func<CapabilityAvailability, bool>? valueFits = null)
    {
        ArgumentNullException.ThrowIfNull(otherSources);
        ArgumentNullException.ThrowIfNull(key);

        var commandedReason = DeviceTargetReason.For(commanded, key, write: true, valueFits);
        if (commandedReason is null) return null;

        var otherReasons = otherSources.Select(descriptor => DeviceTargetReason.For(descriptor, key, write: true, valueFits)).ToArray();
        if (otherReasons.Any(reason => reason is null)) return DeviceModelFindingCodes.TargetUnsupportedBySource;
        return DeviceTargetReason.Closest([commandedReason, .. otherReasons!]);
    }
}
