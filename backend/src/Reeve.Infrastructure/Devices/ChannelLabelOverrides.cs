using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Household;

namespace Reeve.Infrastructure.Devices;

internal static class ChannelLabelOverrides
{
    internal static CapabilityAvailabilityDescriptor? Apply(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyCollection<DeviceChannelLabel> overrides)
        => overrides.Count == 0
            ? descriptor
            : Apply(descriptor, overrides.Select(o => new ChannelOverride(o.CapabilityKey, o.ChannelIndex, o.FriendlyName)).ToList());

    internal static CapabilityAvailabilityDescriptor? Apply(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, string> sourceLabels)
    {
        if (sourceLabels.Count == 0) return descriptor;
        var overrides = new List<ChannelOverride>();
        foreach (var (key, name) in sourceLabels)
        {
            if (HouseholdService.TryClassifyGangKey(key, out var root, out var index))
            {
                overrides.Add(new ChannelOverride(root, index, name));
            }
        }

        return Apply(descriptor, overrides);
    }

    internal static HashSet<(string Root, int Index)> DeclaredChannels(CapabilityAvailabilityDescriptor? descriptor)
    {
        var declared = new HashSet<(string Root, int Index)>();
        foreach (var cap in descriptor?.Capabilities ?? [])
        {
            if (cap.Kind != CapabilityKind.Channel) continue;
            foreach (var channel in cap.Channels ?? []) declared.Add((cap.Key, channel.Number));
            foreach (var label in cap.ChannelLabels ?? []) declared.Add((cap.Key, label.Index));
        }

        return declared;
    }

    internal readonly record struct ChannelOverride(string CapabilityKey, int ChannelIndex, string FriendlyName);

    private static CapabilityAvailabilityDescriptor? Apply(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyCollection<ChannelOverride> overrides)
    {
        if (descriptor is null || overrides.Count == 0)
        {
            return descriptor;
        }

        List<CapabilityAvailability>? rebuiltCapabilities = null;

        for (var i = 0; i < descriptor.Capabilities.Count; i++)
        {
            var cap = descriptor.Capabilities[i];
            var rebuiltCap = ApplyToCapability(cap, overrides);

            if (!ReferenceEquals(rebuiltCap, cap) && rebuiltCapabilities is null)
            {
                rebuiltCapabilities = new List<CapabilityAvailability>(descriptor.Capabilities);
            }

            if (rebuiltCapabilities is not null)
            {
                rebuiltCapabilities[i] = rebuiltCap;
            }
        }

        return rebuiltCapabilities is null
            ? descriptor
            : descriptor with { Capabilities = rebuiltCapabilities };
    }

    private static CapabilityAvailability ApplyToCapability(
        CapabilityAvailability cap,
        IReadOnlyCollection<ChannelOverride> overrides)
    {
        if (cap.Kind != CapabilityKind.Channel)
        {
            return cap;
        }

        if (cap.Channels is { Count: > 0 } channels)
        {
            List<ChannelDeclaration>? rebuiltChannels = null;
            var declaredLabels = new ChannelLabel[channels.Count];
            for (var i = 0; i < channels.Count; i++)
            {
                var channel = channels[i];
                var friendlyName = MatchOverride(overrides, cap.Key, channel.Number);
                var label = friendlyName ?? channel.Label;
                declaredLabels[i] = new ChannelLabel(channel.Number, label);
                if (friendlyName is not null)
                {
                    rebuiltChannels ??= new List<ChannelDeclaration>(channels);
                    rebuiltChannels[i] = channel with { Label = friendlyName };
                }
            }

            return cap with
            {
                Channels = rebuiltChannels ?? channels,
                ChannelLabels = declaredLabels,
            };
        }

        if (cap.ChannelLabels is not { Count: > 0 } labels) return cap;

        List<ChannelLabel>? rebuiltLabels = null;

        for (var i = 0; i < labels.Count; i++)
        {
            var label = labels[i];
            var friendlyName = MatchOverride(overrides, cap.Key, label.Index);

            if (friendlyName is null)
            {
                continue;
            }

            rebuiltLabels ??= new List<ChannelLabel>(labels);
            rebuiltLabels[i] = label with { Label = friendlyName };
        }

        return rebuiltLabels is null
            ? cap
            : cap with { ChannelLabels = rebuiltLabels };
    }

    private static string? MatchOverride(
        IReadOnlyCollection<ChannelOverride> overrides,
        string capabilityKey,
        int channelIndex)
    {
        foreach (var o in overrides)
        {
            if (o.ChannelIndex == channelIndex && string.Equals(o.CapabilityKey, capabilityKey, StringComparison.Ordinal))
            {
                return o.FriendlyName;
            }
        }

        return null;
    }
}
