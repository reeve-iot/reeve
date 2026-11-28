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
            var entry = descriptor?.Capabilities.FirstOrDefault(c =>
                c.Kind == CapabilityKind.Channel &&
                c.Key.Equals($"{type}.channels", StringComparison.OrdinalIgnoreCase));
            var channels = CanonicalChannels.GetCanonicalChannels(entry, state);
            var gangs = channels.Count;
            var gangsOn = channels.Count(channel => channel.IsOn);
            var isOn = gangsOn > 0;
            var isPartial = gangsOn > 0 && gangsOn < gangs;
            return new DeviceOnStateInfo(isOn, level01, isSettable, IsReading: false, isPartial, gangsOn, gangs);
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
