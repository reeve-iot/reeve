using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

public sealed record CollapseReplacement(string OldSourceId, string? OldChannelSourceId, int? OldChannelNumber,
    string NewSourceId, int NewChannelNumber);

public sealed record CollapseOldSource(string ExternalId, Guid SourceId, Guid DeviceId, int DeviceSourceCount,
    IReadOnlyDictionary<string, int> ChannelNumbersBySourceId);

public sealed record CollapseNewDevice(Guid DeviceId, string ExternalId, string? ChannelCapabilityKey,
    IReadOnlySet<int> DeclaredChannelNumbers);

public sealed record CollapseChannelMapping(int? OldChannelNumber, int NewChannelNumber);

public sealed record CollapseDevicePlan(Guid OldDeviceId, IReadOnlyList<CollapseOldSource> RemovedSources, bool RetireDevice,
    IReadOnlyList<CollapseChannelMapping> Mappings);

public sealed record CollapsePlan(Guid NewDeviceId, string? NewChannelCapabilityKey, IReadOnlyList<CollapseDevicePlan> Devices,
    IReadOnlyList<string> Ignored) : IDeviceReferenceMap
{
    private const string ChannelsSuffix = ".channels";

    public bool IsEmpty => Devices.Count == 0;

    public string? MapKey(Guid oldDeviceId, string key)
    {
        if (NewChannelCapabilityKey is not { } channelKey || !channelKey.EndsWith(ChannelsSuffix, StringComparison.Ordinal)) return null;
        var path = channelKey[..^ChannelsSuffix.Length];
        if (ChannelMemberKeys.TryParse(key, out _, out var oldNumber, out var member))
            return Find(oldDeviceId, oldNumber) is { } byChannel ? CanonicalPropertyKey.Format(path, byChannel, member) : null;
        return key.EndsWith(".isOn", StringComparison.Ordinal) && Find(oldDeviceId, null) is { } whole
            ? CanonicalPropertyKey.Format(path, whole, "isOn")
            : null;
    }

    public Guid? MapDevice(Guid oldDeviceId) => Carries(oldDeviceId) ? NewDeviceId : null;

    public (Guid DeviceId, string Key)? MapDeviceKey(Guid oldDeviceId, string key) =>
        Carries(oldDeviceId) && MapKey(oldDeviceId, key) is { } mapped ? (NewDeviceId, mapped) : null;

    public bool Carries(Guid oldDeviceId) => Devices.Any(device => device.OldDeviceId == oldDeviceId && device.Mappings.Count > 0);

    public (string CapabilityKey, int Index)? MapLabel(Guid oldDeviceId, string capabilityKey, int index) =>
        NewChannelCapabilityKey is { } channelKey && (Find(oldDeviceId, index) ?? Find(oldDeviceId, null)) is { } number ? (channelKey, number) : null;

    public int? MapButton(Guid oldDeviceId, int buttonIndex) =>
        NewChannelCapabilityKey == "scenecontroller.channels" ? Find(oldDeviceId, buttonIndex) : null;

    public int? MapWholeDeviceButton(Guid oldDeviceId) =>
        NewChannelCapabilityKey == "scenecontroller.channels" ? Find(oldDeviceId, null) : null;

    private int? Find(Guid oldDeviceId, int? oldChannel) =>
        Devices.FirstOrDefault(device => device.OldDeviceId == oldDeviceId)?.Mappings
            .Where(mapping => mapping.OldChannelNumber == oldChannel).Select(mapping => (int?)mapping.NewChannelNumber).FirstOrDefault();
}

public static class CollapsePlanner
{
    public static CollapsePlan Plan(CollapseNewDevice newDevice, IReadOnlyList<CollapseReplacement> replacements,
        IReadOnlyList<string> replacedSourceIds, IReadOnlyDictionary<string, CollapseOldSource> oldSources)
    {
        var ignored = new List<string>();
        var mine = replacements.Where(item => item.NewSourceId == newDevice.ExternalId).ToList();
        var named = mine.Select(item => item.OldSourceId).Concat(replacedSourceIds).Distinct(StringComparer.Ordinal)
            .Select(id => oldSources.GetValueOrDefault(id)).OfType<CollapseOldSource>().ToList();
        foreach (var own in named.Where(source => source.DeviceId == newDevice.DeviceId))
            ignored.Add($"{own.ExternalId}: is a source of the reporting device and is not replaced.");
        var removed = named.Where(source => source.DeviceId != newDevice.DeviceId).ToList();
        var removedIds = removed.Select(source => source.ExternalId).ToHashSet(StringComparer.Ordinal);

        var takenNew = new HashSet<int>();
        var mappings = new Dictionary<Guid, List<CollapseChannelMapping>>();
        foreach (var replacement in mine.Where(item => removedIds.Contains(item.OldSourceId)))
            MapReplacement(newDevice, replacement, oldSources[replacement.OldSourceId], takenNew, mappings, ignored);

        var devices = removed.GroupBy(source => source.DeviceId).OrderBy(group => group.Key).Select(group =>
        {
            var retire = group.Count() >= group.Max(source => source.DeviceSourceCount);
            return new CollapseDevicePlan(group.Key, group.OrderBy(source => source.ExternalId, StringComparer.Ordinal).ToList(), retire,
                retire && mappings.TryGetValue(group.Key, out var carried) ? carried : []);
        }).ToList();
        return new CollapsePlan(newDevice.DeviceId, newDevice.ChannelCapabilityKey, devices, ignored);
    }

    private static void MapReplacement(CollapseNewDevice newDevice, CollapseReplacement replacement, CollapseOldSource source,
        HashSet<int> takenNew, Dictionary<Guid, List<CollapseChannelMapping>> mappings, List<string> ignored)
    {
        var oldNumber = replacement.OldChannelNumber;
        if (replacement.OldChannelSourceId is { } channelSourceId)
        {
            if (!source.ChannelNumbersBySourceId.TryGetValue(channelSourceId, out var resolved))
            {
                ignored.Add($"{replacement.OldSourceId}: channel '{channelSourceId}' is not declared by the old source, or is declared by more than one of its capabilities; name it by number.");
                return;
            }
            oldNumber = resolved;
        }
        if (newDevice.ChannelCapabilityKey is null || !newDevice.DeclaredChannelNumbers.Contains(replacement.NewChannelNumber))
        {
            ignored.Add($"{replacement.OldSourceId}: new channel {replacement.NewChannelNumber} is not declared by '{newDevice.ExternalId}'.");
            return;
        }
        if (!mappings.TryGetValue(source.DeviceId, out var list))
        {
            list = [];
            mappings[source.DeviceId] = list;
        }

        if (list.Any(item => item.OldChannelNumber == oldNumber))
        {
            ignored.Add($"{replacement.OldSourceId}: old channel {oldNumber?.ToString() ?? "(whole device)"} is already mapped.");
            return;
        }
        if (!takenNew.Add(replacement.NewChannelNumber))
        {
            ignored.Add($"{replacement.OldSourceId}: new channel {replacement.NewChannelNumber} is already taken.");
            return;
        }
        list.Add(new CollapseChannelMapping(oldNumber, replacement.NewChannelNumber));
    }
}
