namespace Reeve.Infrastructure.Helpers;

internal static class HelperIdSegment
{
    private const int Length = 32;

    internal static Guid? Of(string segment) =>
        segment.Length == Length && segment.All(char.IsAsciiHexDigit) ? Guid.ParseExact(segment, "N") : null;
}

internal abstract record HelperTarget
{
    internal sealed record Found(Guid Id, Guid? DeviceId) : HelperTarget;

    internal sealed record None : HelperTarget;

    internal sealed record Several : HelperTarget;
}

internal sealed class HelperNameLookup
{
    private static readonly HelperTarget Missing = new HelperTarget.None();
    private static readonly HelperTarget Ambiguous = new HelperTarget.Several();

    private readonly HashSet<Guid> devices;
    private readonly Dictionary<string, HelperTarget> standalone = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, HelperTarget> helperIds = [];

    internal HelperNameLookup(
        IEnumerable<Guid> liveDevices,
        IEnumerable<(Guid Id, string Name, Guid? DeviceId)> helpers)
    {
        devices = [.. liveDevices];
        foreach (var (id, name, deviceId) in helpers)
        {
            if (deviceId is not { } owner)
                Add(name, new HelperTarget.Found(id, null));
            else if (!devices.Contains(owner))
                continue;
            helperIds[id] = new HelperTarget.Found(id, deviceId);
        }
    }

    internal HelperTarget Find(HelperReference reference) => reference switch
    {
        HelperReference.Device device => devices.Contains(device.Id) ? new HelperTarget.Found(device.Id, device.Id) : Missing,
        HelperReference.Helper helper => standalone.GetValueOrDefault(helper.Segment) ?? FindHelperId(helper.Segment),
        HelperReference.DeviceName => Missing,
        _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
    };

    internal IReadOnlyCollection<Guid>? DevicesReadBy(HelperReference reference) => reference switch
    {
        HelperReference.Device device => devices.Contains(device.Id) ? [device.Id] : null,
        HelperReference.Helper helper => Find(helper) switch
        {
            HelperTarget.Found { DeviceId: { } owner } => [owner],
            HelperTarget.None when HelperIdSegment.Of(helper.Segment) is not null => null,
            _ => [],
        },
        HelperReference.DeviceName => [],
        _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
    };

    private HelperTarget FindHelperId(string segment) =>
        HelperIdSegment.Of(segment) is { } id ? helperIds.GetValueOrDefault(id, Missing) : Missing;

    private void Add(string name, HelperTarget target)
    {
        if (!standalone.TryAdd(name, target))
            standalone[name] = Ambiguous;
    }
}
