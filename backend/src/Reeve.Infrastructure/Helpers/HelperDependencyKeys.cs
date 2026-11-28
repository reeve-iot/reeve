namespace Reeve.Infrastructure.Helpers;

internal static class HelperDependencyKeys
{
    private const string Typed = "device:";
    private const string Raw = "deviceRaw:";

    internal static string? DeviceNameOf(string key)
    {
        var start = key.StartsWith(Typed, StringComparison.Ordinal) ? Typed.Length
            : key.StartsWith(Raw, StringComparison.Ordinal) ? Raw.Length
            : -1;
        if (start < 0)
            return null;
        var colon = key.IndexOf(':', start);
        return colon > start ? key[start..colon] : key[start..];
    }

    internal static HashSet<string> DeviceNames(IEnumerable<string> keys)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (DeviceNameOf(key) is { Length: > 0 } name)
                names.Add(name);
        }

        return names;
    }

    internal static bool Reads(string key, string deviceName) =>
        Reads(key, Typed, deviceName) || Reads(key, Raw, deviceName);

    private static bool Reads(string key, string prefix, string deviceName)
    {
        var span = key.AsSpan();
        if (!span.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var rest = span[prefix.Length..];
        return rest.StartsWith(deviceName, StringComparison.Ordinal)
               && (rest.Length == deviceName.Length || rest[deviceName.Length] == ':');
    }
}
