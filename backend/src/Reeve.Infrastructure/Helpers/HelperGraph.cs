using System.Collections.Frozen;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperGraph
{
    private readonly FrozenDictionary<Guid, string> deviceNames;
    private readonly FrozenDictionary<Guid, FrozenSet<Guid>> byDevice;
    private readonly FrozenDictionary<string, FrozenSet<Guid>> byDeviceName;
    private readonly FrozenDictionary<string, FrozenSet<Guid>> byKey;
    private readonly FrozenDictionary<string, Guid> resolvedNames;
    private readonly FrozenSet<Guid> cycleMembers;

    private HelperGraph(HelperState helpers, DeviceState devices)
    {
        deviceNames = devices.Devices.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.FriendlyName);
        var nameMap = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var keyMap = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var helperRows = helpers.Helpers.Values.Select(helper => (helper.Id, helper.Name, helper.AttachedDeviceId)).ToArray();
        var dependencyRows = helpers.Helpers.Values.SelectMany(helper => helper.DependencyKeys.Select(key => (helper.Id, key))).ToArray();
        foreach (var (helperId, key) in dependencyRows)
        {
            if (!keyMap.TryGetValue(key, out var ids)) keyMap[key] = ids = [];
            ids.Add(helperId);
            if (HelperDependencyKeys.DeviceNameOf(key) is not { Length: > 0 } name) continue;
            if (!nameMap.TryGetValue(name, out ids)) nameMap[name] = ids = [];
            ids.Add(helperId);
        }
        byDeviceName = Freeze(nameMap);
        resolvedNames = devices.Devices.Values
            .Where(record => record.RetiredAtUtc is null && nameMap.ContainsKey(record.FriendlyName))
            .GroupBy(record => record.FriendlyName, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToFrozenDictionary(group => group.Key, group => group.Single().Id, StringComparer.Ordinal);
        byKey = Freeze(keyMap);
        var deviceMap = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (deviceId, record) in devices.Devices)
        {
            if (nameMap.TryGetValue(record.FriendlyName, out var ids)) deviceMap[deviceId] = ids;
        }
        byDevice = Freeze(deviceMap);
        var graph = HelperDependencyGraph.FromSnapshot(helperRows, deviceNames, dependencyRows);
        Cycles = graph.FindCycles();
        cycleMembers = Cycles.SelectMany(cycle => cycle.HelperIds).ToFrozenSet();
        ClockDependents = helpers.Helpers.Values.Where(helper => helper.DependencyKeys.Any(key => key.StartsWith("now:", StringComparison.Ordinal)))
            .Select(helper => helper.Id).ToFrozenSet();
        Dependents = helpers.Helpers.Values.Where(helper => helper.DependencyKeys.Any()).Select(helper => helper.Id).ToFrozenSet();
        HelperIds = helpers.Helpers.Keys.ToFrozenSet();
    }

    private FrozenSet<Guid> HelperIds { get; }
    internal FrozenSet<Guid> ClockDependents { get; }
    internal FrozenSet<Guid> Dependents { get; }
    internal IReadOnlyList<HelperCycleComponent> Cycles { get; }
    internal FrozenSet<Guid> DependentsOfDevice(Guid id) => byDevice.GetValueOrDefault(id) ?? FrozenSet<Guid>.Empty;
    internal FrozenSet<Guid> DependentsOfDeviceName(string name) => byDeviceName.GetValueOrDefault(name) ?? FrozenSet<Guid>.Empty;
    internal FrozenSet<Guid> DependentsOfKey(string key) => byKey.GetValueOrDefault(key) ?? FrozenSet<Guid>.Empty;
    internal bool IsCycleMember(Guid id) => cycleMembers.Contains(id);
    internal bool ContainsHelper(Guid id) => HelperIds.Contains(id);
    internal string? DeviceNameOf(Guid id) => deviceNames.GetValueOrDefault(id);

    internal IEnumerable<Guid> DependentsResolvingDifferentlyThanIn(HelperGraph previous) =>
        byDeviceName
            .Where(pair => previous.byDeviceName.ContainsKey(pair.Key) && previous.ResolutionOf(pair.Key) != ResolutionOf(pair.Key))
            .SelectMany(pair => pair.Value);

    private Guid? ResolutionOf(string name) => resolvedNames.TryGetValue(name, out var id) ? id : null;

    internal static HelperGraph Build(HelperState helpers, DeviceState devices) => new(helpers, devices);

    private static FrozenDictionary<TKey, FrozenSet<Guid>> Freeze<TKey>(Dictionary<TKey, HashSet<Guid>> map) where TKey : notnull =>
        map.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToFrozenSet());
}
