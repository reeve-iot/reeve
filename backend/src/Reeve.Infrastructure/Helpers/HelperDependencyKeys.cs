using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal abstract record HelperReference
{
    internal sealed record Device(string DeviceName) : HelperReference;

    internal sealed record Standalone(string Name) : HelperReference;

    internal sealed record Attached(string DeviceName, string Name) : HelperReference;

    internal static HelperReference? Of(HelperPath path) => path.Segments.Count switch
    {
        1 => new Standalone(path.Segments[0]),
        2 => new Attached(path.Segments[0], path.Segments[1]),
        _ => null,
    };

    internal static HelperReference? Of(string key)
    {
        if (HelperDependencyKeys.DeviceNameOf(key) is { Length: > 0 } deviceName)
            return new Device(deviceName);
        if (!key.StartsWith(HelperDependencyKeys.HelperPrefix, StringComparison.Ordinal))
            return null;
        var rest = key[HelperDependencyKeys.HelperPrefix.Length..];
        return HelperDependencyKeys.HelperDeviceNameOf(key) is { } owner
            ? new Attached(owner, rest[(owner.Length + 1)..])
            : new Standalone(rest);
    }
}

internal static class HelperDependencyKeys
{
    private const string Typed = "device:";
    private const string Raw = "deviceRaw:";
    internal const string HelperPrefix = "helper:";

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

    /// <summary>The device segment of a <c>helper:&lt;device&gt;:&lt;name&gt;</c> key; null for a standalone helper.</summary>
    internal static string? HelperDeviceNameOf(string key)
    {
        if (!key.StartsWith(HelperPrefix, StringComparison.Ordinal))
            return null;
        var colon = key.IndexOf(':', HelperPrefix.Length);
        return colon > HelperPrefix.Length ? key[HelperPrefix.Length..colon] : null;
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
