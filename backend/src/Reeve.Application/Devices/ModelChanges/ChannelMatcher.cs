using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

public sealed record ChannelMatchResult(CapabilityAvailabilityDescriptor Descriptor, IReadOnlyDictionary<int, int?> Renumbered,
    IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> Pairings, bool HasAdoptedIds);

public static class ChannelMatcher
{
    public static ChannelMatchResult Match(CapabilityAvailabilityDescriptor? stored, CapabilityAvailabilityDescriptor incoming)
    {
        Validate(incoming);
        if (stored is null) return new(incoming, new Dictionary<int, int?>(), new Dictionary<string, IReadOnlyDictionary<int, int>>(StringComparer.Ordinal), false);
        var oldCaps = stored.Capabilities.Where(x => x.Kind == CapabilityKind.Channel).ToDictionary(x => x.Key, StringComparer.Ordinal);
        var changes = new Dictionary<int, int?>();
        var pairings = new Dictionary<string, IReadOnlyDictionary<int, int>>(StringComparer.Ordinal);
        var hasAdoptedIds = false;
        var updated = incoming.Capabilities.ToArray();
        for (var i = 0; i < updated.Length; i++)
        {
            var next = updated[i];
            if (next.Kind != CapabilityKind.Channel) continue;
            var before = oldCaps.GetValueOrDefault(next.Key);
            var old = Declarations(before);
            var current = Declarations(next).ToArray();
            if (current.Length == 0)
            {
                continue;
            }
            var usedOld = new HashSet<int>();
            var matchedIncoming = new Dictionary<int, int>();
            var merged = new List<ChannelDeclaration>();

            MatchBySourceId(old, current, usedOld, matchedIncoming);
            MatchByNumber(old, current, usedOld, matchedIncoming);

            var perCapability = new Dictionary<int, int>();
            MergeChannels(old, current, matchedIncoming, merged, perCapability, changes, ref hasAdoptedIds);
            pairings[next.Key] = perCapability;
            updated[i] = next with
            {
                Channels = merged,
                ChannelLabels = merged.Select(x => new ChannelLabel(x.Number, x.Label)).ToArray()
            };
        }
        var mergedType = incoming.DeviceType == DeviceType.Unknown ? stored.DeviceType : incoming.DeviceType;
        return new(incoming with { Capabilities = updated, DeviceType = mergedType }, changes, pairings, hasAdoptedIds);
    }

    private static void MatchBySourceId(
        IReadOnlyList<ChannelDeclaration> old,
        ChannelDeclaration[] current,
        HashSet<int> usedOld,
        Dictionary<int, int> matchedIncoming)
    {
        var oldById = old.Select((channel, index) => (channel, index))
            .Where(x => x.channel.SourceId is not null)
            .GroupBy(x => x.channel.SourceId!, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);

        for (var currentIndex = 0; currentIndex < current.Length; currentIndex++)
        {
            var channel = current[currentIndex];
            if (channel.SourceId is null || !oldById.TryGetValue(channel.SourceId, out var entry)) continue;
            usedOld.Add(entry.index);
            matchedIncoming[currentIndex] = entry.index;
        }
    }

    private static void MatchByNumber(
        IReadOnlyList<ChannelDeclaration> old,
        ChannelDeclaration[] current,
        HashSet<int> usedOld,
        Dictionary<int, int> matchedIncoming)
    {
        for (var currentIndex = 0; currentIndex < current.Length; currentIndex++)
        {
            var channel = current[currentIndex];
            if (current.Count(x => x.Number == channel.Number) != 1) continue;
            if (matchedIncoming.ContainsKey(currentIndex)) continue;
            if (old.Count(x => x.Number == channel.Number) > 1) continue;
            var candidates = old.Select((value, index) => (value, index))
                .Where(x => x.value.Number == channel.Number && !usedOld.Contains(x.index)).ToArray();
            if (candidates.Length != 1) continue;
            usedOld.Add(candidates[0].index);
            matchedIncoming[currentIndex] = candidates[0].index;
        }
    }

    private static void MergeChannels(
        IReadOnlyList<ChannelDeclaration> old,
        ChannelDeclaration[] current,
        Dictionary<int, int> matchedIncoming,
        List<ChannelDeclaration> merged,
        Dictionary<int, int> perCapability,
        Dictionary<int, int?> changes,
        ref bool hasAdoptedIds)
    {
        for (var currentIndex = 0; currentIndex < current.Length; currentIndex++)
        {
            var channel = current[currentIndex];
            if (matchedIncoming.TryGetValue(currentIndex, out var oldIndex))
                MergeMatched(old, channel, old[oldIndex], merged, perCapability, changes, ref hasAdoptedIds);
            else merged.Add(channel);
        }
    }

    private static void MergeMatched(
        IReadOnlyList<ChannelDeclaration> old,
        ChannelDeclaration channel,
        ChannelDeclaration match,
        List<ChannelDeclaration> merged,
        Dictionary<int, int> perCapability,
        Dictionary<int, int?> changes,
        ref bool hasAdoptedIds)
    {
        var id = channel.SourceId ?? match.SourceId;
        if (match.SourceId is null && channel.SourceId is not null) hasAdoptedIds = true;
        merged.Add(channel with { SourceId = id });
        if (old.Count(x => x.Number == match.Number) > 1) return;
        if (match.Number != channel.Number && id is not null) changes[match.Number] = channel.Number;
        else if (match.SourceId is not null && channel.SourceId is not null && match.SourceId != channel.SourceId)
            changes[match.Number] = null;
        perCapability[match.Number] = channel.Number;
    }

    private static IReadOnlyList<ChannelDeclaration> Declarations(CapabilityAvailability? capability)
        => CanonicalDescriptor.ReadChannels(capability);

    private static void Validate(CapabilityAvailabilityDescriptor descriptor)
    {
        if (descriptor.Capabilities.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != descriptor.Capabilities.Count)
            throw new ArgumentException("Capability keys must be unique.", nameof(descriptor));
        var allNumbers = new HashSet<int>();
        foreach (var capability in descriptor.Capabilities.Where(x => x.Kind == CapabilityKind.Channel))
        {
            var rawChannels = CanonicalDescriptor.ReadRawChannels(capability);
            if (rawChannels.Count == 0) throw new ArgumentException("Channel capabilities must declare at least one channel.", nameof(descriptor));
            var numbers = DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability) ?? new HashSet<int>();
            if (numbers.Count != rawChannels.Count) throw new ArgumentException("Channel numbers must be unique.", nameof(descriptor));
            if (numbers.Any(number => !allNumbers.Add(number))) throw new ArgumentException("Channel numbers must be unique within a device.", nameof(descriptor));
            var ids = rawChannels.Where(x => x.SourceId is not null).Select(x => x.SourceId).ToArray();
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw new ArgumentException("Channel identities must be unique.", nameof(descriptor));
        }
    }
}
