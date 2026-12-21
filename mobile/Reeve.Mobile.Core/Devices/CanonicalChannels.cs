using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed record CanonicalChannel(
    int Index,
    string Label,
    bool IsOn,
    bool Controllable,
    IReadOnlyList<ChannelMemberDeclaration>? Members = null)
{
    public bool DeclaresIsOn => Members is null || Members.Any(member => member.Member == ChannelMemberKeys.IsOn);
}

public static class ChannelCommandability
{
    public static bool IsCommandableChannel(bool deviceControllable, bool channelControllable) =>
        deviceControllable && channelControllable;
}

public static class CanonicalChannels
{
    public static IReadOnlyList<CanonicalChannel> GetCanonicalChannels(
        CapabilityAvailability? entry,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState)
    {
        if (entry is null)
        {
            return [];
        }

        var root = entry.Key;

        bool ReadIsOn(int index)
        {
            if (canonicalState is not null &&
                canonicalState.TryGetValue($"{root}[{index}].isOn", out var value) &&
                value is { Kind: CapabilityKind.Toggle })
            {
                return value.Toggle ?? false;
            }

            return false;
        }

        if (entry.Kind != CapabilityKind.Channel)
        {
            return [];
        }

        var declarations = entry.Channels is { Count: > 0 }
            ? entry.Channels.Select(channel => (Number: channel.Number, channel.Label, Controllable: IsOnControllable(channel), channel.Members))
            : entry.ChannelLabels?.Select(channel => (Number: channel.Index, channel.Label, Controllable: entry.Controllable, Members: (IReadOnlyList<ChannelMemberDeclaration>?)null))
                ?? [];
        return declarations
            .Select(channel => new CanonicalChannel(channel.Number, channel.Label, ReadIsOn(channel.Number), channel.Controllable, channel.Members))
            .ToArray();
    }

    public static IReadOnlyList<CanonicalChannel> GetGangs(
        CapabilityAvailability? entry,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState) =>
        GetCanonicalChannels(entry, canonicalState).Where(channel => channel.DeclaresIsOn).ToArray();

    private static bool IsOnControllable(ChannelDeclaration channel) =>
        channel.Members is null
            ? channel.Controllable
            : channel.Members.FirstOrDefault(member => member.Member == ChannelMemberKeys.IsOn)?.Controllable ?? false;
}
