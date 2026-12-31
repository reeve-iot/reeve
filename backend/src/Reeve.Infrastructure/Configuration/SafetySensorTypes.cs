using Reeve.Contracts;

namespace Reeve.Infrastructure.Configuration;

internal static class SafetySensorTypes
{
    private static readonly HashSet<string> Types =
        new(StringComparer.OrdinalIgnoreCase) { DeviceTypes.SmokeCoDetector, DeviceTypes.GasDetector };

    public static bool Contains(string? deviceType) => deviceType is not null && Types.Contains(deviceType);
}
