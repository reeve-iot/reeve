namespace Reeve.Infrastructure.Helpers;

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

    private readonly Dictionary<string, HelperTarget> devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HelperTarget> standalone = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Device, string Name), HelperTarget> attached = [];

    internal HelperNameLookup(
        IEnumerable<(Guid Id, string Name)> liveDevices,
        IEnumerable<(Guid Id, string Name, Guid? DeviceId)> helpers)
    {
        var deviceNames = new Dictionary<Guid, string>();
        foreach (var (id, name) in liveDevices)
        {
            deviceNames[id] = name;
            Add(devices, name, new HelperTarget.Found(id, id));
        }

        foreach (var (id, name, deviceId) in helpers)
        {
            if (deviceId is not { } owner)
                Add(standalone, name, new HelperTarget.Found(id, null));
            else if (deviceNames.TryGetValue(owner, out var deviceName))
                Add(attached, (deviceName, name), new HelperTarget.Found(id, owner));
        }
    }

    internal HelperTarget Find(HelperReference reference) => reference switch
    {
        HelperReference.Device device => devices.GetValueOrDefault(device.DeviceName, Missing),
        HelperReference.Standalone helper => standalone.GetValueOrDefault(helper.Name, Missing),
        HelperReference.Attached helper => attached.GetValueOrDefault((helper.DeviceName, helper.Name), Missing),
        _ => throw new InvalidOperationException($"Unknown helper reference {reference.GetType().Name}."),
    };

    private static void Add<TKey>(Dictionary<TKey, HelperTarget> targets, TKey key, HelperTarget target) where TKey : notnull
    {
        if (!targets.TryAdd(key, target))
            targets[key] = Ambiguous;
    }
}
