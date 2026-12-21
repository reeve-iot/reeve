using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.Application.Devices;

public static class TemperatureReadings
{
    public static IReadOnlyList<string> KeySuffixes { get; } = [".temperature", ".currentTemperature"];

    public static bool IsReadingKey(string key) =>
        !ChannelMemberKeys.TryParse(key, out _, out _, out _)
        && KeySuffixes.Any(suffix => key.EndsWith(suffix, StringComparison.Ordinal));

    public static bool AnyDeclared(string deviceType, IEnumerable<CapabilityAvailabilityDescriptor?> sourceDescriptors)
    {
        foreach (var descriptor in sourceDescriptors)
        {
            if (descriptor is not null)
            {
                if (descriptor.Capabilities.Any(capability => capability.Kind == CapabilityKind.Number && IsReadingKey(capability.Key)))
                {
                    return true;
                }
            }
            else if (Enum.TryParse<Reeve.Contracts.Devices.Canonical.DeviceType>(deviceType, ignoreCase: true, out var type)
                && CanonicalCapabilityCatalog.All.TryGetValue(type, out var catalogue)
                && catalogue.Any(entry => entry.Kind == CapabilityKind.Number && IsReadingKey(entry.Key)))
            {
                return true;
            }
        }

        return false;
    }
}
