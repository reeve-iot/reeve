using Reeve.Contracts.Devices.Canonical;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Devices.ModelFindings;

public sealed record DeviceSourceModel(CapabilityAvailabilityDescriptor? Descriptor, string DeviceType, bool HostOwned)
{
    public bool AwaitingDescription =>
        Descriptor is null && !HostOwned
        && Enum.TryParse<CanonicalDeviceType>(DeviceType, ignoreCase: true, out var type)
        && Enum.IsDefined(type)
        && type is not (CanonicalDeviceType.Unknown or CanonicalDeviceType.Coordinator);
}
