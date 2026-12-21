using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

public enum DescriptorDeltaCategory { Additive, Breaking }
public enum DescriptorChangeClassification { None, Additive, Breaking, Mixed }
public enum DescriptorDeltaKind
{
    ChannelAdded = 0, ChannelRemoved = 1, ChannelRenumbered = 2, ChannelIdentityChanged = 3, ChannelLabelChanged = 4,
    ChannelControllabilityChanged = 5, CapabilityAdded = 6, CapabilityRemoved = 7, CapabilityKindChanged = 8,
    CapabilityControllabilityChanged = 9, CapabilityLabelChanged = 10, ValueDomainChanged = 11, OptionMetadataChanged = 12,
    CriticalityChanged = 13, DeviceTypeChanged = 14, DeviceTypeAssigned = 15,
    OptionAdded = 16, OptionRemoved = 17, AllowedTokensCleared = 18, AllowedTokensRestricted = 19
}
public sealed record DescriptorDelta(DescriptorDeltaKind Kind, DescriptorDeltaCategory Category, string? Key = null,
    int? OldNumber = null, int? NewNumber = null, string? Label = null);
public sealed record DescriptorDiffResult(IReadOnlyList<DescriptorDelta> Deltas, DescriptorChangeClassification Classification,
    bool CanonicallyEqual = false, bool HasAdoptedIds = false, bool AdoptionOnly = false);

public static class DescriptorDiff
{
    public static DescriptorDiffResult Compute(CapabilityAvailabilityDescriptor? stored, CapabilityAvailabilityDescriptor incoming,
        DeviceType logicalDeviceType)
    {
        var changes = new List<DescriptorDelta>();
        var typeDelta = TypeDelta(stored?.DeviceType ?? DeviceType.Unknown, incoming.DeviceType, logicalDeviceType);
        if (typeDelta is not null) changes.Add(typeDelta);
        var matched = ChannelMatcher.Match(stored, incoming);
        if (stored is null)
        {
            foreach (var cap in incoming.Capabilities)
            {
                changes.Add(new(cap.Kind == CapabilityKind.Channel ? DescriptorDeltaKind.ChannelAdded : DescriptorDeltaKind.CapabilityAdded,
                    DescriptorDeltaCategory.Additive, cap.Key));
            }
            return Result(changes, canonicallyEqual: false, matched.HasAdoptedIds);
        }
        var before = CanonicalDescriptor.Normalize(stored)!.Capabilities.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var after = CanonicalDescriptor.Normalize(matched.Descriptor)!.Capabilities.ToDictionary(x => x.Key, StringComparer.Ordinal);
        foreach (var key in before.Keys.Union(after.Keys, StringComparer.Ordinal))
            DiffCapability(key, before, after, matched, changes);
        var canonicallyEqual = CanonicalDescriptor.Equals(stored, matched.Descriptor);
        var adoptionOnly = matched.HasAdoptedIds && changes.Count == 0
            && CanonicalDescriptor.Equals(stored, WithoutAdoptedIds(stored, matched));
        return Result(changes, canonicallyEqual, matched.HasAdoptedIds, adoptionOnly);
    }

    private static void DiffCapability(string key, Dictionary<string, CapabilityAvailability> before,
        Dictionary<string, CapabilityAvailability> after, ChannelMatchResult matched, List<DescriptorDelta> changes)
    {
        before.TryGetValue(key, out var old); after.TryGetValue(key, out var next);
        if (old is null)
        {
            changes.Add(new(next!.Kind == CapabilityKind.Channel ? DescriptorDeltaKind.ChannelAdded : DescriptorDeltaKind.CapabilityAdded,
                DescriptorDeltaCategory.Additive, key)); return;
        }
        if (next is null)
        {
            changes.Add(new(old.Kind == CapabilityKind.Channel ? DescriptorDeltaKind.ChannelRemoved : DescriptorDeltaKind.CapabilityRemoved,
                DescriptorDeltaCategory.Breaking, key)); return;
        }
        if (old.Kind != next.Kind) { changes.Add(new(DescriptorDeltaKind.CapabilityKindChanged, DescriptorDeltaCategory.Breaking, key)); return; }
        if (old.Controllable != next.Controllable) changes.Add(new(DescriptorDeltaKind.CapabilityControllabilityChanged, DescriptorDeltaCategory.Additive, key));
        if (old.Label != next.Label) changes.Add(new(DescriptorDeltaKind.CapabilityLabelChanged, DescriptorDeltaCategory.Additive, key));
        if (old.IsCritical != next.IsCritical) changes.Add(new(DescriptorDeltaKind.CriticalityChanged, DescriptorDeltaCategory.Additive, key));
        if (old.Unit != next.Unit || old.Min != next.Min || old.Max != next.Max || old.Step != next.Step)
            changes.Add(new(DescriptorDeltaKind.ValueDomainChanged, DescriptorDeltaCategory.Breaking, key));
        var tokenDelta = TokenDelta(old.AllowedTokens, next.AllowedTokens);
        if (tokenDelta is not null) changes.Add(new(tokenDelta.Value.Kind, tokenDelta.Value.Category, key));
        if (!CanonicalDescriptor.OptionsEqual(old.Options, next.Options)) changes.Add(new(DescriptorDeltaKind.OptionMetadataChanged, DescriptorDeltaCategory.Additive, key));
        if (old.Kind == CapabilityKind.Channel)
            CompareChannels(old, next, matched.Pairings.GetValueOrDefault(key) ?? new Dictionary<int, int>(), changes);
    }

    private static (DescriptorDeltaKind Kind, DescriptorDeltaCategory Category)? TokenDelta(
        IReadOnlyList<string>? old, IReadOnlyList<string>? next)
    {
        if (old is null) return next is null ? null : (DescriptorDeltaKind.AllowedTokensRestricted, DescriptorDeltaCategory.Breaking);
        if (next is null) return (DescriptorDeltaKind.AllowedTokensCleared, DescriptorDeltaCategory.Additive);
        if (old.Except(next, StringComparer.Ordinal).Any()) return (DescriptorDeltaKind.OptionRemoved, DescriptorDeltaCategory.Breaking);
        return next.Except(old, StringComparer.Ordinal).Any() ? (DescriptorDeltaKind.OptionAdded, DescriptorDeltaCategory.Additive) : null;
    }

    private static CapabilityAvailabilityDescriptor WithoutAdoptedIds(CapabilityAvailabilityDescriptor stored,
        ChannelMatchResult match)
    {
        var old = stored.Capabilities.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var capabilities = match.Descriptor.Capabilities.Select(capability =>
        {
            if (capability.Kind != CapabilityKind.Channel || !old.TryGetValue(capability.Key, out var previous)) return capability;
            var oldChannels = CanonicalDescriptor.ReadChannels(previous);
            var adoptedNumbers = oldChannels.Where(x => x.SourceId is null)
                .Select(x => match.Pairings.GetValueOrDefault(capability.Key)?.GetValueOrDefault(x.Number))
                .Where(x => x.HasValue).Select(x => x!.Value).ToHashSet();
            var channels = capability.Channels?.Select(x => adoptedNumbers.Contains(x.Number)
                ? x with { SourceId = null } : x).ToArray();
            var labels = capability.ChannelLabels;
            return capability with { Channels = channels, ChannelLabels = labels };
        }).ToArray();
        return match.Descriptor with { Capabilities = capabilities };
    }

    private static void CompareChannels(CapabilityAvailability old, CapabilityAvailability next,
        IReadOnlyDictionary<int, int> pairings, List<DescriptorDelta> changes)
    {
        var oldChannels = CanonicalDescriptor.ReadChannels(old);
        var newChannels = CanonicalDescriptor.ReadChannels(next);
        var pairedIncoming = new HashSet<int>();
        foreach (var prior in oldChannels)
        {
            var current = pairings.TryGetValue(prior.Number, out var newNumber)
                ? newChannels.SingleOrDefault(x => x.Number == newNumber) : null;
            if (current is null) { changes.Add(new(DescriptorDeltaKind.ChannelRemoved, DescriptorDeltaCategory.Breaking, old.Key, prior.Number, Label: prior.Label)); continue; }
            pairedIncoming.Add(current.Number);
            ComparePairedChannel(old.Key, prior, current, changes);
        }
        foreach (var current in newChannels)
            if (!pairedIncoming.Contains(current.Number))
                changes.Add(new(DescriptorDeltaKind.ChannelAdded, DescriptorDeltaCategory.Additive, old.Key, null, current.Number));
    }

    private static void ComparePairedChannel(string key, ChannelDeclaration prior, ChannelDeclaration current, List<DescriptorDelta> changes)
    {
        if (prior.Number != current.Number) changes.Add(new(DescriptorDeltaKind.ChannelRenumbered, DescriptorDeltaCategory.Breaking, key, prior.Number, current.Number, prior.Label));
        if (prior.SourceId is not null && current.SourceId is not null && prior.SourceId != current.SourceId)
            changes.Add(new(DescriptorDeltaKind.ChannelIdentityChanged, DescriptorDeltaCategory.Breaking, key, prior.Number, current.Number, prior.Label));
        if (prior.Label != current.Label) changes.Add(new(DescriptorDeltaKind.ChannelLabelChanged, DescriptorDeltaCategory.Additive, key, prior.Number, current.Number));
        if (prior.Controllable != current.Controllable) changes.Add(new(DescriptorDeltaKind.ChannelControllabilityChanged, DescriptorDeltaCategory.Additive, key, prior.Number, current.Number));
        CompareMembers(key, prior, current, changes);
    }

    private static void CompareMembers(string key, ChannelDeclaration prior, ChannelDeclaration current, List<DescriptorDelta> changes)
    {
        var root = key[..key.LastIndexOf(".channels", StringComparison.Ordinal)];
        var before = MembersOf(prior);
        var after = MembersOf(current);
        foreach (var (member, old) in before)
        {
            var memberKey = CanonicalPropertyKey.Format(root, current.Number, member);
            if (!after.TryGetValue(member, out var next))
            {
                changes.Add(new(DescriptorDeltaKind.CapabilityRemoved, DescriptorDeltaCategory.Breaking, memberKey, prior.Number, current.Number));
                continue;
            }

            if (member != ChannelMemberDeclarations.IsOnMember && old.Controllable != next.Controllable)
                changes.Add(new(DescriptorDeltaKind.CapabilityControllabilityChanged, DescriptorDeltaCategory.Additive, memberKey, prior.Number, current.Number));
            if (!SameDeclaredValue(old.Min, next.Min) || !SameDeclaredValue(old.Max, next.Max) || !SameDeclaredValue(old.Step, next.Step))
                changes.Add(new(DescriptorDeltaKind.ValueDomainChanged, DescriptorDeltaCategory.Breaking, memberKey, prior.Number, current.Number));
            var tokenDelta = TokenDelta(old.AllowedTokens, next.AllowedTokens);
            if (tokenDelta is not null)
                changes.Add(new(tokenDelta.Value.Kind, tokenDelta.Value.Category, memberKey, prior.Number, current.Number));
        }

        foreach (var member in after.Keys.Where(member => !before.ContainsKey(member)))
            changes.Add(new(DescriptorDeltaKind.CapabilityAdded, DescriptorDeltaCategory.Additive,
                CanonicalPropertyKey.Format(root, current.Number, member), prior.Number, current.Number));
    }

    private static bool SameDeclaredValue(double? prior, double? current) =>
        EqualityComparer<double?>.Default.Equals(prior, current);

    private static Dictionary<string, ChannelMemberDeclaration> MembersOf(ChannelDeclaration channel) =>
        channel.Members is { } members
            ? members.ToDictionary(member => member.Member, StringComparer.Ordinal)
            : new Dictionary<string, ChannelMemberDeclaration>(StringComparer.Ordinal)
            {
                [ChannelMemberDeclarations.IsOnMember] = new(ChannelMemberDeclarations.IsOnMember, channel.Controllable),
            };

    private static DescriptorDelta? TypeDelta(DeviceType stored, DeviceType reported, DeviceType logical)
    {
        if (reported == DeviceType.Unknown) return null;
        if (logical == DeviceType.Unknown) return Assigned();
        if (logical != reported) return new(DescriptorDeltaKind.DeviceTypeChanged, DescriptorDeltaCategory.Breaking);
        return stored != reported ? Assigned() : null;

        static DescriptorDelta Assigned() => new(DescriptorDeltaKind.DeviceTypeAssigned, DescriptorDeltaCategory.Additive);
    }

    private static DescriptorDiffResult Result(List<DescriptorDelta> changes, bool canonicallyEqual,
        bool hasAdoptedIds = false, bool adoptionOnly = false)
    {
        var categories = changes.Select(x => x.Category).Distinct().ToArray();
        var classification = categories.Length switch { 0 => DescriptorChangeClassification.None, 1 when categories[0] == DescriptorDeltaCategory.Additive => DescriptorChangeClassification.Additive, 1 => DescriptorChangeClassification.Breaking, _ => DescriptorChangeClassification.Mixed };
        return new(changes, classification, canonicallyEqual, hasAdoptedIds, adoptionOnly);
    }
}
