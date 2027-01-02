using System.Collections.Frozen;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Helpers;

public sealed class HelperGraph
{
    private readonly FrozenDictionary<Guid, FrozenSet<Guid>> byDevice;
    private readonly FrozenDictionary<string, FrozenSet<Guid>> byKey;
    private readonly FrozenDictionary<string, HelperTarget> targets;
    private readonly FrozenDictionary<Guid, FrozenSet<Guid>> byHelper;
    private readonly FrozenSet<Guid> cycleMembers;

    private HelperGraph(HelperState helpers, DeviceState devices)
    {
        var deviceNames = devices.Devices.ToDictionary(pair => pair.Key, pair => pair.Value.FriendlyName);
        var keyMap = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var helperRows = helpers.Helpers.Values.Select(helper => (helper.Id, helper.Name, helper.AttachedDeviceId)).ToArray();
        var dependencyRows = helpers.Helpers.Values.SelectMany(helper => helper.DependencyKeys.Select(key => (helper.Id, key))).ToArray();
        foreach (var (helperId, key) in dependencyRows)
        {
            if (!keyMap.TryGetValue(key, out var ids)) keyMap[key] = ids = [];
            ids.Add(helperId);
        }
        byKey = Freeze(keyMap);
        var lookup = new HelperNameLookup(
            devices.Devices.Values.Where(record => record.RetiredAtUtc is null).Select(record => record.Id),
            helperRows);
        var found = new Dictionary<string, HelperTarget>(StringComparer.Ordinal);
        var deviceMap = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (key, readers) in keyMap)
        {
            if (HelperReference.Of(key) is not { } reference) continue;
            found[key] = lookup.Find(reference);
            if (reference is HelperReference.Device device && devices.Devices.ContainsKey(device.Id))
                Include(deviceMap, device.Id, readers);
        }
        targets = found.ToFrozenDictionary(StringComparer.Ordinal);
        byDevice = Freeze(deviceMap);
        var helperMap = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (key, target) in found)
        {
            if (target is HelperTarget.Found helper && HelperReference.Of(key) is HelperReference.Helper)
                Include(helperMap, helper.Id, keyMap[key]);
        }
        byHelper = Freeze(helperMap);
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
    internal FrozenSet<Guid> DependentsOfHelper(Guid id) => byHelper.GetValueOrDefault(id) ?? FrozenSet<Guid>.Empty;
    internal FrozenSet<Guid> DependentsOfKey(string key) => byKey.GetValueOrDefault(key) ?? FrozenSet<Guid>.Empty;
    internal bool IsCycleMember(Guid id) => cycleMembers.Contains(id);
    internal bool ContainsHelper(Guid id) => HelperIds.Contains(id);

    internal IEnumerable<Guid> DependentsResolvingDifferentlyThanIn(HelperGraph previous) =>
        targets
            .Where(pair => previous.targets.TryGetValue(pair.Key, out var was) && was != pair.Value)
            .SelectMany(pair => byKey[pair.Key]);

    internal static HelperGraph Build(HelperState helpers, DeviceState devices) => new(helpers, devices);

    private static void Include(Dictionary<Guid, HashSet<Guid>> map, Guid key, IEnumerable<Guid> readers)
    {
        if (!map.TryGetValue(key, out var ids)) map[key] = ids = [];
        ids.UnionWith(readers);
    }

    private static FrozenDictionary<TKey, FrozenSet<Guid>> Freeze<TKey>(Dictionary<TKey, HashSet<Guid>> map) where TKey : notnull =>
        map.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.ToFrozenSet());
}
