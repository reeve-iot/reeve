namespace Reeve.Infrastructure.Helpers;

internal static class HelperIdSegment
{
    private const int Length = 32;

    internal static Guid? Of(string segment) =>
        segment.Length == Length && segment.All(char.IsAsciiHexDigit) ? Guid.ParseExact(segment, "N") : null;
}

internal abstract record HelperTarget
{
    internal sealed record Found(Guid Id, Guid? DeviceId, bool ById = false) : HelperTarget;

    internal sealed record None : HelperTarget;

    internal sealed record Several : HelperTarget;
}

internal sealed class HelperNameLookup
{
    private static readonly HelperTarget Missing = new HelperTarget.None();
    private static readonly HelperTarget Ambiguous = new HelperTarget.Several();

    private readonly Dictionary<Guid, string> deviceNames = [];
    private readonly Dictionary<string, List<Guid>> devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HelperTarget> standalone = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Device, string Name), HelperTarget> attached = [];
    private readonly Dictionary<Guid, HelperTarget> helperIds = [];

    internal HelperNameLookup(
        IEnumerable<(Guid Id, string Name)> liveDevices,
        IEnumerable<(Guid Id, string Name, Guid? DeviceId)> helpers)
    {
        foreach (var (id, name) in liveDevices)
        {
            if (!deviceNames.TryAdd(id, name))
                continue;
            if (!devices.TryGetValue(name, out var bearers))
                devices[name] = bearers = [];
            bearers.Add(id);
        }

        foreach (var (id, name, deviceId) in helpers)
        {
            if (deviceId is not { } owner)
                Add(standalone, name, new HelperTarget.Found(id, null));
            else if (deviceNames.TryGetValue(owner, out var deviceName))
                Add(attached, (deviceName, name), new HelperTarget.Found(id, owner));
            else
                continue;
            helperIds[id] = new HelperTarget.Found(id, deviceId, ById: true);
        }
    }

    internal HelperTarget Find(HelperReference reference) => reference switch
    {
        HelperReference.Device device => FindDevice(device.DeviceName),
        HelperReference.Standalone helper => standalone.GetValueOrDefault(helper.Name) ?? FindHelperId(helper.Name),
        HelperReference.Attached helper => attached.GetValueOrDefault((helper.DeviceName, helper.Name), Missing),
        _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
    };

    internal IReadOnlyCollection<Guid>? DevicesReadBy(HelperReference reference) => reference switch
    {
        HelperReference.Device device => Find(device) switch
        {
            HelperTarget.Found { ById: true } found => [found.Id],
            _ => devices.GetValueOrDefault(device.DeviceName)
                 ?? (HelperIdSegment.Of(device.DeviceName) is null ? [] : null),
        },
        HelperReference.Standalone helper => Find(helper) switch
        {
            HelperTarget.Found { DeviceId: { } owner } => [owner],
            HelperTarget.None when HelperIdSegment.Of(helper.Name) is not null => null,
            _ => [],
        },
        HelperReference.Attached helper => devices.GetValueOrDefault(helper.DeviceName) ?? [],
        _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
    };

    private HelperTarget FindDevice(string segment)
    {
        if (HelperIdSegment.Of(segment) is { } id && deviceNames.ContainsKey(id))
            return new HelperTarget.Found(id, id, ById: true);

        return devices.GetValueOrDefault(segment) switch
        {
            null => Missing,
            [var only] => new HelperTarget.Found(only, only),
            _ => Ambiguous,
        };
    }

    private HelperTarget FindHelperId(string segment) =>
        HelperIdSegment.Of(segment) is { } id ? helperIds.GetValueOrDefault(id, Missing) : Missing;

    private static void Add<TKey>(Dictionary<TKey, HelperTarget> targets, TKey key, HelperTarget target) where TKey : notnull
    {
        if (!targets.TryAdd(key, target))
            targets[key] = Ambiguous;
    }
}
