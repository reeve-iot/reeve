using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Plugins;

internal static class ChannelDeclarationRules
{
    internal static bool HasInvalidDeclaration(
        CapabilityAvailabilityDescriptor descriptor,
        out string capabilityKey,
        out string reason)
    {
        var refusal = FindRefusal(descriptor);
        capabilityKey = refusal?.CapabilityKey ?? string.Empty;
        reason = refusal?.Reason ?? string.Empty;
        return refusal is not null;
    }

    private static Refusal? FindRefusal(CapabilityAvailabilityDescriptor descriptor)
    {
        if (descriptor.Capabilities.Select(capability => capability.Key).Distinct(StringComparer.Ordinal).Count() != descriptor.Capabilities.Count)
        {
            return new Refusal(string.Empty, "duplicate capability keys");
        }

        var channelNumbers = new HashSet<int>();
        foreach (var capability in descriptor.Capabilities.Where(capability => capability.Kind == CapabilityKind.Channel))
        {
            var reason = capability.Channels is { } channels
                ? DeclarationsRefusal(channels, channelNumbers)
                : LabelsRefusal(capability.ChannelLabels, channelNumbers);
            if (reason is not null)
            {
                return new Refusal(capability.Key, reason);
            }
        }

        return null;
    }

    private static string? DeclarationsRefusal(IReadOnlyList<ChannelDeclaration> channels, HashSet<int> channelNumbers)
    {
        if (channels.Count == 0)
        {
            return "channel list has no declarations";
        }

        if (channels.GroupBy(channel => channel.Number).Any(group => group.Count() > 1))
        {
            return "multiple declarations use the same channel number";
        }

        var channelIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            if (!channelNumbers.Add(channel.Number))
            {
                return "channel numbers must be unique within a device";
            }

            if (channel.SourceId is not null && !channelIds.Add(channel.SourceId))
            {
                return "channel identities must be unique";
            }
        }

        return null;
    }

    private static string? LabelsRefusal(IReadOnlyList<ChannelLabel>? labels, HashSet<int> channelNumbers)
    {
        if (labels is null)
        {
            return "channel capability has no declarations";
        }

        if (labels.Count == 0)
        {
            return "channel labels have no declarations";
        }

        if (labels.GroupBy(label => label.Index).Any(group => group.Count() > 1))
        {
            return "multiple channel labels use the same index";
        }

        return labels.Any(label => !channelNumbers.Add(label.Index))
            ? "channel numbers must be unique within a device"
            : null;
    }

    private sealed record Refusal(string CapabilityKey, string Reason);
}
