using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed record DeviceOnStateInfo(
    bool IsOn,
    double? Level01,
    bool IsSettable,
    bool IsReading,
    bool IsPartial,
    int GangsOn,
    int Gangs);

public static class DeviceOnState
{
    private static readonly string[] LevelKeySuffixes = [".brightness", ".percent", ".position", ".level"];

    public static bool CountsAsOn(TypedDeviceSummaryResponse s) => CountsAsOn(s, Evaluate(s));

    public static bool CountsAsOn(TypedDeviceSummaryResponse s, DeviceOnStateInfo evaluated) =>
        !DeviceReachability.IsUnreachable(s) && evaluated.IsOn;

    public static DeviceOnStateInfo Evaluate(TypedDeviceSummaryResponse s)
    {
        var type = s.DeviceType?.Trim().ToLowerInvariant() ?? string.Empty;
        var descriptor = s.AvailabilityDescriptor;
        var state = s.CanonicalState;

        var levelCap = descriptor?.Capabilities.FirstOrDefault(c =>
            c is { Kind: CapabilityKind.Number, Controllable: true } && IsLevelKey(c.Key));
        var isSettable = levelCap is not null;
        var level01 = ReadLevel01(levelCap, state);

        if (DeviceControlGangs.IsChannelDeviceType(type))
        {
            return Channels(type, descriptor, state, level01, isSettable);
        }

        if (type == EvChargerType)
        {
            return EvCharger(descriptor, state);
        }

        var onKey = ResolveOnKey(type);
        var hasOnCapability =
            (state is not null && state.ContainsKey(onKey)) ||
            (descriptor?.Capabilities.Any(c =>
                c.Kind == CapabilityKind.Toggle &&
                c.Key.Equals(onKey, StringComparison.OrdinalIgnoreCase)) ?? false);

        if (!hasOnCapability)
        {
            return new DeviceOnStateInfo(
                IsOn: false, Level01: null, IsSettable: false, IsReading: true,
                IsPartial: false, GangsOn: 0, Gangs: 0);
        }

        var scalarOn = state is not null &&
            state.TryGetValue(onKey, out var onValue) &&
            onValue is { Kind: CapabilityKind.Toggle } && onValue.Toggle == true;

        return new DeviceOnStateInfo(
            scalarOn, level01, isSettable, IsReading: false, IsPartial: false, GangsOn: 0, Gangs: 0);
    }

    private static DeviceOnStateInfo Channels(
        string type,
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        double? level01,
        bool isSettable)
    {
        var entry = descriptor?.Capabilities.FirstOrDefault(c =>
            c.Kind == CapabilityKind.Channel &&
            c.Key.Equals($"{type}.channels", StringComparison.OrdinalIgnoreCase));
        var channels = CanonicalChannels.GetGangs(entry, state);
        if (entry is not null && channels.Count == 1)
        {
            var (declared, level) = DimmableLevel(entry, channels[0], state);
            if (declared)
            {
                level01 = level;
                isSettable = true;
            }
        }

        var gangs = channels.Count;
        var gangsOn = channels.Count(channel => channel.IsOn);
        var isOn = gangsOn > 0;
        var isPartial = gangsOn > 0 && gangsOn < gangs;
        return new DeviceOnStateInfo(isOn, level01, isSettable, IsReading: false, isPartial, gangsOn, gangs);
    }

    private const string EvChargerType = "evcharger";

    private const string EvChargerStateKey = "evcharger.state";

    private const string EvChargerEnabledKey = "evcharger.chargingEnabled";

    private static readonly string[] ActiveEvChargerStates = ["plugged_in_charging", "plugged_in_discharging"];

    private static DeviceOnStateInfo EvCharger(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        var declared = descriptor?.Capabilities.Any(c => c.Key is EvChargerStateKey or EvChargerEnabledKey) ?? false;
        var reported = state is not null && (state.ContainsKey(EvChargerStateKey) || state.ContainsKey(EvChargerEnabledKey));
        var active = state is not null
            && state.TryGetValue(EvChargerStateKey, out var token)
            && token is { Text: string text }
            && ActiveEvChargerStates.Contains(text, StringComparer.Ordinal);
        return new DeviceOnStateInfo(
            active, Level01: null, IsSettable: false, IsReading: !declared && !reported,
            IsPartial: false, GangsOn: 0, Gangs: 0);
    }

    private static (bool Declared, double? Level01) DimmableLevel(
        CapabilityAvailability entry,
        CanonicalChannel channel,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        var declaration = channel.Members?.FirstOrDefault(member => member.Member == ChannelMemberKeys.Brightness);
        if (declaration is not { Controllable: true } || !entry.Controllable)
        {
            return (false, null);
        }

        var key = ChannelMemberKeys.Key(entry.Key, channel.Index, ChannelMemberKeys.Brightness);
        var level = state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Number, Number: double number }
            ? Math.Clamp(number / 100.0, 0.0, 1.0)
            : (double?)null;
        return (true, level);
    }

    private static double? ReadLevel01(
        CapabilityAvailability? levelCap,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        if (levelCap is null || state is null)
        {
            return null;
        }

        if (state.TryGetValue(levelCap.Key, out var value) &&
            value is { Kind: CapabilityKind.Number, Number: not null })
        {
            return Math.Clamp(value.Number.Value / 100.0, 0.0, 1.0);
        }

        return null;
    }

    private static string ResolveOnKey(string type) => type == "valve" ? "valve.isOpen" : $"{type}.isOn";

    private static bool IsLevelKey(string key) =>
        LevelKeySuffixes.Any(suffix => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
}
