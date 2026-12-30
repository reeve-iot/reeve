using System.Text.Json;
using Reeve.Application.Devices.Canonical;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Analytics;

internal static class HeldCapabilityKeys
{
    public static IReadOnlySet<string>? Of(JsonDocument? typedState, JsonDocument? capabilityDescriptor)
    {
        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(capabilityDescriptor);
        return CanonicalDeviceStateReader.ReadTypedState(typedState, descriptor) is { } state
            ? CanonicalDeviceStateMap.Build(state, descriptor)
                .Where(capability => capability.Value is not null)
                .Select(capability => capability.Key)
                .ToHashSet(StringComparer.Ordinal)
            : null;
    }
}
