using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

public enum ExposureChange { Removed, ReIdentified, ReadOnly, ControllableAgain, Added }

public sealed record ExposureAnnotationEntry(string? CapabilityKey, int? ChannelNumber, int? NewChannelNumber, ExposureChange Change);

public sealed record ExposureAnnotation(IReadOnlyList<ExposureAnnotationEntry> Entries, bool WarrantsAlert)
{
    public static ExposureAnnotation Empty { get; } = new([], false);
}

public static class ExposureAnnotator
{
    public static ExposureAnnotation Annotate(CapabilityAvailabilityDescriptor? oldDescriptor, CapabilityAvailabilityDescriptor newDescriptor,
        DeviceType oldDeviceType, Guid oldDeviceId, Guid newDeviceId, ModelChangePathKind path, bool isExposed, bool isActiveSource)
    {
        ArgumentNullException.ThrowIfNull(newDescriptor);
        if (!isExposed || !isActiveSource || path != ModelChangePathKind.Structural) return ExposureAnnotation.Empty;

        var old = (oldDescriptor ?? new(oldDeviceType, [])) with { DeviceType = oldDeviceType };
        var current = newDescriptor.DeviceType == DeviceType.Unknown ? newDescriptor with { DeviceType = oldDeviceType } : newDescriptor;
        var before = BridgeEndpointSet.Of(old, oldDeviceId);
        var after = BridgeEndpointSet.Of(current, newDeviceId);
        var entries = oldDeviceId != newDeviceId ? Rehomed(before, after) : InPlace(old, current, before, after);
        var ordered = entries.Distinct().OrderBy(e => e.CapabilityKey ?? "", StringComparer.Ordinal)
            .ThenBy(e => e.ChannelNumber ?? -1).ThenBy(e => e.Change).ToArray();
        return ordered.Length == 0 ? ExposureAnnotation.Empty
            : new(ordered, ordered.Any(e => e.Change is ExposureChange.Removed or ExposureChange.ReIdentified or ExposureChange.ReadOnly));
    }

    public static ExposureAnnotation ForCollapse(CapabilityAvailabilityDescriptor descriptor, Guid deviceId)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var entries = BridgeEndpointSet.Of(descriptor, deviceId).Values.Select(endpoint => Entry(endpoint, null, ExposureChange.ReIdentified))
            .Distinct().OrderBy(e => e.CapabilityKey ?? "", StringComparer.Ordinal).ThenBy(e => e.ChannelNumber ?? -1).ToArray();
        return entries.Length == 0 ? ExposureAnnotation.Empty : new(entries, true);
    }

    public static IReadOnlyList<ExposureAnnotationEntry> ForCollapsedAway(string? ownerChannelKey, IReadOnlyList<CollapseChannelMapping> mappings)
        => mappings.Count == 0 ? [new(null, null, null, ExposureChange.Removed)]
            : mappings.Select(mapping => new ExposureAnnotationEntry(ownerChannelKey, mapping.OldChannelNumber, mapping.NewChannelNumber, ExposureChange.ReIdentified))
                .Distinct().ToArray();

    private static IEnumerable<ExposureAnnotationEntry> Rehomed(IReadOnlyDictionary<string, BridgeEndpoint> before,
        IReadOnlyDictionary<string, BridgeEndpoint> after)
    {
        foreach (var endpoint in before.Values) yield return Entry(endpoint, null, ExposureChange.ReIdentified);
        foreach (var endpoint in after.Values.Where(a => !before.Values.Any(b => b.Kind == a.Kind && b.Number == a.Number)))
            yield return Entry(endpoint, null, ExposureChange.Added);
    }

    private static IEnumerable<ExposureAnnotationEntry> InPlace(CapabilityAvailabilityDescriptor oldDescriptor,
        CapabilityAvailabilityDescriptor newDescriptor, IReadOnlyDictionary<string, BridgeEndpoint> before,
        IReadOnlyDictionary<string, BridgeEndpoint> after)
    {
        var successors = Successors(oldDescriptor, newDescriptor, before, after, out var identityChanged);
        foreach (var (id, old) in before)
        {
            if (!successors.TryGetValue(id, out var nextId)) { yield return Entry(old, null, ExposureChange.Removed); continue; }
            var next = after[nextId];
            if (nextId != id) yield return Entry(old, next.Number, ExposureChange.ReIdentified);
            else if (identityChanged.Contains(id)) yield return Entry(old, null, ExposureChange.ReIdentified);
            if (old.Controllable is { } was && next.Controllable is { } now && was != now)
                yield return Entry(next, null, now ? ExposureChange.ControllableAgain : ExposureChange.ReadOnly);
        }
        var successorIds = successors.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var endpoint in after.Where(a => !successorIds.Contains(a.Key)).Select(a => a.Value))
            yield return Entry(endpoint, null, ExposureChange.Added);
    }

    private static Dictionary<string, string> Successors(CapabilityAvailabilityDescriptor oldDescriptor,
        CapabilityAvailabilityDescriptor newDescriptor, IReadOnlyDictionary<string, BridgeEndpoint> before,
        IReadOnlyDictionary<string, BridgeEndpoint> after, out HashSet<string> identityChanged)
    {
        identityChanged = new HashSet<string>(StringComparer.Ordinal);
        var successors = new Dictionary<string, string>(StringComparer.Ordinal);
        var key = BridgeEndpointSet.FanOutKey(oldDescriptor.DeviceType);
        var paired = new Dictionary<int, int>();
        var oldChannels = new Dictionary<int, ChannelDeclaration>();
        var newChannels = new Dictionary<int, ChannelDeclaration>();
        if (key is not null && key == BridgeEndpointSet.FanOutKey(newDescriptor.DeviceType))
            paired = PairFanOutChannels(oldDescriptor, newDescriptor, key, oldChannels, newChannels, paired);
        foreach (var (id, endpoint) in before)
        {
            if (oldChannels.ContainsKey(endpoint.Number))
                ResolveFanOutSuccessor(id, endpoint, after, oldChannels, newChannels, paired, successors, identityChanged);
            else if (after.ContainsKey(id)) successors[id] = id;
        }
        return successors;
    }

    private static Dictionary<int, int> PairFanOutChannels(CapabilityAvailabilityDescriptor oldDescriptor,
        CapabilityAvailabilityDescriptor newDescriptor, string key, Dictionary<int, ChannelDeclaration> oldChannels,
        Dictionary<int, ChannelDeclaration> newChannels, Dictionary<int, int> paired)
    {
        foreach (var channel in BridgeEndpointSet.Declared(oldDescriptor.Capabilities.FirstOrDefault(c => c.Key == key))) oldChannels[channel.Number] = channel;
        foreach (var channel in BridgeEndpointSet.Declared(newDescriptor.Capabilities.FirstOrDefault(c => c.Key == key))) newChannels[channel.Number] = channel;
        if (ChannelMatcher.Match(oldDescriptor, newDescriptor).Pairings.TryGetValue(key, out var pairings))
            paired = pairings.Where(p => oldChannels.ContainsKey(p.Key) && newChannels.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => p.Value);
        return paired;
    }

    private static void ResolveFanOutSuccessor(string id, BridgeEndpoint endpoint, IReadOnlyDictionary<string, BridgeEndpoint> after,
        Dictionary<int, ChannelDeclaration> oldChannels, Dictionary<int, ChannelDeclaration> newChannels, Dictionary<int, int> paired,
        Dictionary<string, string> successors, HashSet<string> identityChanged)
    {
        if (!paired.TryGetValue(endpoint.Number, out var number))
        {
            if (newChannels.Count == 0 && after.ContainsKey(id)) successors[id] = id;
            return;
        }
        var nextId = after.First(a => a.Value.Number == number && a.Value.Kind == endpoint.Kind).Key;
        successors[id] = nextId;
        if (oldChannels[endpoint.Number].SourceId is { } oldIdentity && newChannels[number].SourceId is { } newIdentity && oldIdentity != newIdentity)
            identityChanged.Add(id);
    }

    private static ExposureAnnotationEntry Entry(BridgeEndpoint endpoint, int? newNumber, ExposureChange change)
        => new(endpoint.CapabilityKey, endpoint.Kind == BridgeEndpointKind.Single ? null : endpoint.Number, newNumber, change);
}
