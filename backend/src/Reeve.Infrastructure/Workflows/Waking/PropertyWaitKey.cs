using System.Diagnostics.CodeAnalysis;

namespace Reeve.Infrastructure.Workflows.Waking;

internal static class PropertyWaitKey
{
    private const char Separator = '/';
    private const int DeviceIdLength = 36;

    public static string OfDevice(Guid deviceId) => deviceId.ToString("D");

    public static string Of(Guid deviceId, string property) => $"{OfDevice(deviceId)}{Separator}{property}";

    public static bool TryParse(string key, out Guid deviceId, [NotNullWhen(true)] out string? property)
    {
        deviceId = Guid.Empty;
        property = null;
        if (key.IndexOf(Separator) != DeviceIdLength
            || key.Length == DeviceIdLength + 1
            || !Guid.TryParseExact(key.AsSpan(0, DeviceIdLength), "D", out deviceId))
        {
            return false;
        }

        property = key[(DeviceIdLength + 1)..];
        return true;
    }
}
