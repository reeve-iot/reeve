using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal abstract record HelperReference
{
    internal sealed record Device(Guid Id) : HelperReference;

    internal sealed record Helper(string Segment) : HelperReference;

    internal sealed record DeviceName(string Name, string? HelperName) : HelperReference;

    internal static HelperReference? Of(HelperPath path) =>
        path.Segments.Count == 1 ? new Helper(path.Segments[0]) : null;

    internal static HelperReference? Of(string key)
    {
        if (HelperDependencyKeys.DeviceSegmentOf(key) is { Length: > 0 } segment)
            return HelperIdSegment.Of(segment) is { } id ? new Device(id) : new DeviceName(segment, null);
        if (!key.StartsWith(HelperDependencyKeys.HelperPrefix, StringComparison.Ordinal))
            return null;
        var rest = key[HelperDependencyKeys.HelperPrefix.Length..];
        return HelperDependencyKeys.HelperDeviceNameOf(key) is { } owner
            ? new DeviceName(owner, rest[(owner.Length + 1)..])
            : new Helper(rest);
    }
}

internal static class HelperDependencyKeys
{
    private const string Typed = "device:";
    private const string Raw = "deviceRaw:";
    internal const string HelperPrefix = "helper:";

    internal static string? DeviceSegmentOf(string key)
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

    internal static HashSet<string> DeviceSegments(IEnumerable<string> keys)
    {
        var segments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (DeviceSegmentOf(key) is { Length: > 0 } segment)
                segments.Add(segment);
        }

        return segments;
    }
}
