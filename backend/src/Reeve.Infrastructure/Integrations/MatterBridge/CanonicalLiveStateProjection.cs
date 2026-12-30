using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed record CanonicalLiveStateProjection(
    Guid SourceId,
    long Version,
    bool Online,
    CanonicalDeviceState CanonicalState,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State)
{
    public static CanonicalLiveStateProjection? From(Domain.Entities.LogicalDevice device)
    {
        var canonical = CanonicalDeviceStateReader.Read(device);
        var sourceId = device.ActiveSourceId;
        if (canonical is null || sourceId is null) return null;
        var availability = DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson);
        return new CanonicalLiveStateProjection(sourceId.Value, device.CurrentState?.StateVersion ?? 0,
            device.Availability == Domain.Entities.DeviceAvailability.Online,
            canonical,
            CanonicalDeviceStateMap.Build(canonical, availability));
    }
}
