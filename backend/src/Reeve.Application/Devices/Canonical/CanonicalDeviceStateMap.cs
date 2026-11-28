using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.Canonical;

public static class CanonicalDeviceStateMap
{
    public static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> Build(
        CanonicalDeviceState state,
        CapabilityAvailabilityDescriptor? descriptor)
    {
        ArgumentNullException.ThrowIfNull(state);
        state = state.WithDescriptor(descriptor);

        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal);

        if (descriptor is not null)
        {
            foreach (var capability in descriptor.Capabilities)
            {
                AddEntry(map, state, capability.Key, capability.Kind, ChannelNumbers(capability));
            }

            return map;
        }

        if (CanonicalCapabilityCatalog.All.TryGetValue(state.Device.Type, out var catalogEntries))
        {
            foreach (var entry in catalogEntries)
            {
                AddEntry(map, state, entry.Key, entry.Kind, channelNumbers: null);
            }
        }

        return map;
    }

    private static void AddEntry(
        Dictionary<string, CanonicalCapabilityStateValue?> map,
        CanonicalDeviceState state,
        string key,
        CapabilityKind kind,
        IReadOnlySet<int>? channelNumbers)
    {
        map[key] = ReadValue(state, key, kind);

        if (kind == CapabilityKind.Channel)
        {
            AddChannelEntries(map, state.Device, key, channelNumbers);
        }
    }

    private static void AddChannelEntries(
        Dictionary<string, CanonicalCapabilityStateValue?> map,
        CanonicalContracts.CanonicalDevice device,
        string channelsKey,
        IReadOnlySet<int>? channelNumbers)
    {
        const string channelsSuffix = ".channels";
        if (!channelsKey.EndsWith(channelsSuffix, StringComparison.Ordinal))
        {
            return;
        }

        var root = channelsKey[..^channelsSuffix.Length];

        switch (device)
        {
            case CanonicalContracts.SwitchDevice sw:
                foreach (var channel in sw.Channels.Where(c => channelNumbers?.Contains(c.Index) == true))
                {
                    map[$"{root}.channels[{channel.Index}].isOn"] =
                        new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: channel.IsOn);
                }

                break;

            case CanonicalContracts.OutletDevice outlet:
                foreach (var channel in outlet.Channels.Where(c => channelNumbers?.Contains(c.Index) == true))
                {
                    map[$"{root}.channels[{channel.Index}].isOn"] =
                        new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: channel.IsOn);
                }

                break;
        }
    }

    private static IReadOnlySet<int>? ChannelNumbers(CapabilityAvailability capability) =>
        DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability);

    private static CanonicalCapabilityStateValue? ReadValue(CanonicalDeviceState state, string key, CapabilityKind kind)
    {
        switch (kind)
        {
            case CapabilityKind.Toggle:
                return state.TryGetToggle(key, out var boolean)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: boolean)
                    : null;

            case CapabilityKind.Number:
                return state.TryGetNumber(key, out var number)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: number)
                    : null;

            case CapabilityKind.Enum:
                return state.TryGetEnum(key, out var token)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: token)
                    : null;

            case CapabilityKind.Text:
                return state.TryGetText(key, out var text)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: text)
                    : null;

            case CapabilityKind.OpenEnum:
                return state.TryGetOpenEnum(key, out var openEnumText)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.OpenEnum, Text: openEnumText)
                    : null;

            case CapabilityKind.TokenSet:
                return TryReadTokenSet(state, key, out var tokens)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = tokens }
                    : null;

            case CapabilityKind.Color:
                return TryReadColor(state, key, out var color)
                    ? new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: color)
                    : null;

            case CapabilityKind.Channel:
            default:
                return null;
        }
    }

    private static bool TryReadTokenSet(CanonicalDeviceState state, string key, out IReadOnlyList<string>? tokens)
    {
        if (string.Equals(key, "vacuum.selectedAreas", StringComparison.Ordinal)
            && state.Device is CanonicalContracts.VacuumDevice { SelectedAreas: { } selectedAreas })
        {
            tokens = Reported(selectedAreas);
            return true;
        }

        tokens = null;
        return false;
    }

    private static IReadOnlyList<string> Reported(IReadOnlyList<string> tokens)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var distinct = new List<string>(tokens.Count);
        var named = new List<string>(tokens.Count);
        foreach (var token in tokens)
        {
            if (!seen.Add(token))
            {
                continue;
            }

            distinct.Add(token);
            if (!string.IsNullOrWhiteSpace(token))
            {
                named.Add(token);
            }
        }

        return named.Count == 0 && distinct.Count > 0 ? distinct : named;
    }

    private static bool TryReadColor(CanonicalDeviceState state, string key, out CanonicalContracts.ColorValue? color)
    {
        if (string.Equals(key, "light.color", StringComparison.Ordinal)
            && state.Device is CanonicalContracts.LightDevice { Color: { } lightColor })
        {
            color = lightColor;
            return true;
        }

        color = null;
        return false;
    }
}
