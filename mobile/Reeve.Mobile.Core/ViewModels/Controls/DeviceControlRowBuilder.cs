using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class DeviceControlRowBuilder
{
    public sealed record Result(IReadOnlyList<DeviceControlRow> Controls, IReadOnlyList<DeviceControlRow> Readings);

    private const string ColorModeKey = "light.colorMode";
    private const string HueSaturationToken = "hs";

    public static Result Build(
        TypedDeviceDetailResponse detail,
        bool canControl,
        Func<DeviceCommandValue, Task> send,
        AreaNaming? areas = null)
    {
        var descriptor = DeviceReachability.ControllableDescriptor(detail);
        if (descriptor is null || descriptor.Capabilities.Count == 0)
        {
            return new Result([], []);
        }

        var state = detail.CanonicalState;
        areas ??= AreaNaming.From(descriptor, null);
        var controls = new List<DeviceControlRow>();
        var readings = new List<DeviceControlRow>();

        var supportsHueSaturation = descriptor.Capabilities.Any(capability =>
            string.Equals(capability.Key, ColorModeKey, StringComparison.OrdinalIgnoreCase)
            && capability.AllowedTokens?.Contains(HueSaturationToken, StringComparer.OrdinalIgnoreCase) == true);

        var boostDuration = descriptor.Capabilities.FirstOrDefault(c => c.Key == WaterHeaterBoost.DurationKey);
        var boostEnterable = boostDuration is { Controllable: true };

        foreach (var declared in descriptor.Capabilities)
        {
            var capability = declared.Key == WaterHeaterBoost.BoostKey && !boostEnterable
                ? declared with { Controllable = false }
                : declared;

            if (capability.Key == WaterHeaterBoost.DurationKey)
            {
                if (capability.Controllable)
                {
                    controls.Add(new NumberControlRow(
                        capability.Key, WaterHeaterBoost.DurationLabel, canControl,
                        min: null, max: null, step: null, unit: null, value: 0,
                        _ => Task.CompletedTask, reported: false)
                    {
                        EntryHint = WaterHeaterBoost.RangeHint(capability),
                    });
                }

                continue;
            }

            if (capability.Kind == CapabilityKind.Channel && DeclaresMembers(capability))
            {
                AddMemberChannel(capability, state, canControl, send, areas, controls, readings, supportsHueSaturation);
                continue;
            }

            AddRow(capability, state, canControl, send, areas, controls, readings, supportsHueSaturation);
        }

        return new Result(controls, readings);
    }

    private static void AddRow(
        CapabilityAvailability capability,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        bool canControl,
        Func<DeviceCommandValue, Task> send,
        AreaNaming areas,
        List<DeviceControlRow> controls,
        List<DeviceControlRow> readings,
        bool supportsHueSaturation)
    {
        var interactive = capability.Controllable && canControl;

        if (!capability.Controllable)
        {
            readings.Add(new ReadingControlRow(capability.Key, capability.Label, capability.Kind, ReadDisplay(state, capability, areas), capability.Unit));
            return;
        }

        switch (capability.Kind)
        {
            case CapabilityKind.Toggle:
                controls.Add(new ToggleControlRow(capability.Key, capability.Label, interactive, ReadToggleOrNull(state, capability.Key), send) { IsCritical = capability.IsCritical });
                break;

            case CapabilityKind.Number:
                var reported = ReadNumber(state, capability.Key);
                controls.Add(new NumberControlRow(
                    capability.Key, capability.Label, interactive,
                    capability.Min, capability.Max, capability.Step, capability.Unit,
                    reported ?? capability.Min ?? 0,
                    send,
                    reported is not null) { IsCritical = capability.IsCritical });
                break;

            case CapabilityKind.Enum when (capability.AllowedTokens?.Count ?? 0) == 0:
                readings.Add(new ReadingControlRow(capability.Key, capability.Label, capability.Kind, ReadDisplay(state, capability, areas), capability.Unit));
                break;

            case CapabilityKind.Enum:
                controls.Add(new EnumControlRow(
                    capability.Key, capability.Label, interactive,
                    capability.AllowedTokens ?? [], ReadText(state, capability.Key), isOpenEnum: false, send) { IsCritical = capability.IsCritical });
                break;

            case CapabilityKind.OpenEnum when (capability.AllowedTokens?.Count ?? 0) == 0:
                controls.Add(new TextControlRow(capability.Key, capability.Label, interactive, ReadText(state, capability.Key), send, CapabilityKind.OpenEnum) { IsCritical = capability.IsCritical });
                break;

            case CapabilityKind.OpenEnum:
                controls.Add(new EnumControlRow(
                    capability.Key, capability.Label, interactive,
                    capability.AllowedTokens ?? [], ReadText(state, capability.Key), isOpenEnum: true, send) { IsCritical = capability.IsCritical });
                break;

            case CapabilityKind.Text:
                controls.Add(new TextControlRow(capability.Key, capability.Label, interactive, ReadText(state, capability.Key), send) { IsCritical = capability.IsCritical });
                break;

            case CapabilityKind.Channel:
                controls.Add(BuildChannelRow(capability, state, interactive, send));
                break;

            case CapabilityKind.Color:
                controls.Add(new ColorControlRow(
                    capability.Key, capability.Label, interactive,
                    ReadColor(state, capability.Key), send, supportsHueSaturation) { IsCritical = capability.IsCritical });
                break;

            default:
                readings.Add(new ReadingControlRow(capability.Key, capability.Label, capability.Kind, ReadDisplay(state, capability, areas), capability.Unit));
                break;
        }
    }

    private static bool DeclaresMembers(CapabilityAvailability capability) =>
        capability.Channels?.Any(channel => channel.Members is not null) == true;

    private const string ChannelsSuffix = ".channels";

    private const string MemberLabelSeparator = " · ";

    private static void AddMemberChannel(
        CapabilityAvailability capability,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        bool canControl,
        Func<DeviceCommandValue, Task> send,
        AreaNaming areas,
        List<DeviceControlRow> controls,
        List<DeviceControlRow> readings,
        bool supportsHueSaturation)
    {
        var channels = CanonicalChannels.GetCanonicalChannels(capability, state);
        var names = ChannelNaming.Resolve(channels.Select(channel => (string?)channel.Label).ToArray());
        var root = capability.Key.EndsWith(ChannelsSuffix, StringComparison.Ordinal) ? capability.Key[..^ChannelsSuffix.Length] : capability.Key;

        var gangs = new List<ToggleControlRow>();
        var memberCapabilities = new List<CapabilityAvailability>();
        for (var position = 0; position < channels.Count; position++)
        {
            var channel = channels[position];
            foreach (var declaration in channel.Members ?? [])
            {
                if (declaration.Member == ChannelMemberKeys.IsOn)
                {
                    gangs.Add(MemberGang(capability, state, channel, names[position].Text, canControl, send));
                    continue;
                }

                if (!CanonicalChannelMembers.TryGet(root, declaration.Member, out var entry))
                {
                    continue;
                }

                var label = MemberLabel(channels.Count, names[position].Text, entry.Label);
                var instance = new CapabilityAvailability(
                    ChannelMemberKeys.Key(capability.Key, channel.Index, declaration.Member),
                    entry.Kind,
                    capability.Controllable && declaration.Controllable,
                    label,
                    AllowedTokens: declaration.AllowedTokens ?? entry.AllowedTokens,
                    Unit: entry.Unit,
                    Min: Narrowed(declaration.Min, entry.Min, Math.Max),
                    Max: Narrowed(declaration.Max, entry.Max, Math.Min),
                    Step: declaration.Step) { IsCritical = capability.IsCritical };
                memberCapabilities.Add(instance);
            }
        }

        if (gangs.Count > 0)
        {
            AddMemberGangs(
                capability, state, gangs, names.Any(name => name.IsFallback), canControl, areas, controls, readings);
        }

        foreach (var memberCapability in memberCapabilities)
        {
            AddRow(memberCapability, state, canControl, send, areas, controls, readings, supportsHueSaturation);
        }
    }

    private static ToggleControlRow MemberGang(
        CapabilityAvailability capability,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        CanonicalChannel channel,
        string name,
        bool canControl,
        Func<DeviceCommandValue, Task> send)
    {
        var key = ChannelMemberKeys.Key(capability.Key, channel.Index, ChannelMemberKeys.IsOn);
        return new ToggleControlRow(
            key, name,
            ChannelCommandability.IsCommandableChannel(capability.Controllable && canControl, channel.Controllable),
            ReadToggleOrNull(state, key), send) { IsCritical = capability.IsCritical };
    }

    private static string MemberLabel(int channelCount, string channelName, string entryLabel) =>
        channelCount == 1 ? entryLabel : channelName + MemberLabelSeparator + entryLabel;

    private static void AddMemberGangs(
        CapabilityAvailability capability,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        List<ToggleControlRow> gangs,
        bool fallbackNames,
        bool canControl,
        AreaNaming areas,
        List<DeviceControlRow> controls,
        List<DeviceControlRow> readings)
    {
        if (capability.Controllable)
        {
            controls.Add(new ChannelControlRow(capability.Key, capability.Label, capability.Controllable && canControl, gangs, fallbackNames) { IsCritical = capability.IsCritical });
        }
        else
        {
            readings.AddRange(gangs.Select(gang => new ReadingControlRow(
                gang.Key, gang.Label, CapabilityKind.Toggle, ReadDisplay(state, new CapabilityAvailability(gang.Key, CapabilityKind.Toggle, false, gang.Label), areas))));
        }
    }

    private static double? Narrowed(double? declared, double? catalogue, Func<double, double, double> pick) =>
        declared is double d ? (catalogue is double c ? pick(d, c) : d) : catalogue;

    private static ChannelControlRow BuildChannelRow(
        CapabilityAvailability capability,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        bool interactive,
        Func<DeviceCommandValue, Task> send)
    {
        var channels = CanonicalChannels.GetCanonicalChannels(capability, state);

        var names = ChannelNaming.Resolve(channels.Select(channel => (string?)channel.Label).ToArray());

        var gangs = channels
            .Select((channel, position) => new ToggleControlRow(
                $"{capability.Key}[{channel.Index}].isOn",
                names[position].Text,
                ChannelCommandability.IsCommandableChannel(interactive, channel.Controllable),
                channel.IsOn,
                send) { IsCritical = capability.IsCritical })
            .ToArray();

        return new ChannelControlRow(capability.Key, capability.Label, interactive, gangs, names.Any(name => name.IsFallback)) { IsCritical = capability.IsCritical };
    }

    public static bool IsSameSurface(IReadOnlyList<DeviceControlRow> live, IReadOnlyList<DeviceControlRow> rebuilt)
    {
        if (live.Count != rebuilt.Count)
        {
            return false;
        }

        for (var index = 0; index < live.Count; index++)
        {
            if (!IsSameRow(live[index], rebuilt[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSameRow(DeviceControlRow live, DeviceControlRow rebuilt)
    {
        if (live.GetType() != rebuilt.GetType()
            || !string.Equals(live.Key, rebuilt.Key, StringComparison.Ordinal)
            || !string.Equals(live.Label, rebuilt.Label, StringComparison.Ordinal)
            || live.Kind != rebuilt.Kind
            || live.IsControllable != rebuilt.IsControllable
            || live.IsCritical != rebuilt.IsCritical)
        {
            return false;
        }

        return (live, rebuilt) switch
        {
            (NumberControlRow a, NumberControlRow b) =>
                a.Minimum.Equals(b.Minimum)
                && a.Maximum.Equals(b.Maximum)
                && Nullable.Equals(a.Step, b.Step)
                && string.Equals(a.Unit, b.Unit, StringComparison.Ordinal)
                && a.HasRange == b.HasRange
                && a.HasDeclaredRange == b.HasDeclaredRange,

            (EnumControlRow a, EnumControlRow b) =>
                a.Options.Select(option => option.Token).SequenceEqual(b.Options.Select(option => option.Token), StringComparer.Ordinal),

            (ChannelControlRow a, ChannelControlRow b) => IsSameSurface(a.Gangs, b.Gangs),

            (ReadingControlRow a, ReadingControlRow b) => string.Equals(a.Unit, b.Unit, StringComparison.Ordinal),

            (ColorControlRow a, ColorControlRow b) => a.SupportsHueSaturation == b.SupportsHueSaturation,

            _ => true,
        };
    }

    public static void ApplyState(
        IEnumerable<DeviceControlRow> rows,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        AreaNaming areas)
    {
        foreach (var row in rows)
        {
            switch (row)
            {
                case ToggleControlRow toggle:
                    toggle.SetStateSilently(ReadToggleOrNull(state, toggle.Key));
                    break;
                case NumberControlRow number:
                    number.SetStateSilently(ReadNumber(state, number.Key));
                    break;
                case EnumControlRow enumRow:
                    enumRow.SetStateSilently(ReadText(state, enumRow.Key));
                    break;
                case TextControlRow text:
                    text.SetStateSilently(ReadText(state, text.Key));
                    break;
                case ColorControlRow color:
                    color.SetStateSilently(ReadColor(state, color.Key));
                    break;
                case ChannelControlRow channel:
                    foreach (var gang in channel.Gangs)
                    {
                        gang.SetStateSilently(ReadToggleOrNull(state, gang.Key));
                    }

                    break;
                case ReadingControlRow reading:
                    reading.SetStateSilently(CanonicalValueFormatter.Value(state, reading.Key, reading.Unit, areas));
                    break;
            }
        }
    }

    private static bool? ReadToggleOrNull(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Toggle } ? value.Toggle : null;

    private static double? ReadNumber(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Number } ? value.Number : null;

    private static string? ReadText(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null && state.TryGetValue(key, out var value) && value is not null ? value.Text : null;

    private static ColorValue? ReadColor(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Color } ? value.Color : null;

    private static string ReadDisplay(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, CapabilityAvailability capability, AreaNaming areas)
        => CanonicalValueFormatter.Value(state, capability.Key, capability.Unit, areas);
}
