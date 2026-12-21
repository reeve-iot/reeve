using System.Text.RegularExpressions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed record TileSwitchPlan(IReadOnlyList<string> Keys, bool IsOn, bool IsReported);

public static partial class TileToggle
{
    private static readonly Dictionary<DeviceCategory, string[]> ActionLists = new()
    {
        [DeviceCategory.Light] = ["light.isOn", "light.brightness"],
        [DeviceCategory.Switch] = ["switch.channels[].isOn"],
        [DeviceCategory.Outlet] = ["outlet.channels[].isOn"],
        [DeviceCategory.Fan] = ["fan.isOn", "fan.percent"],
        [DeviceCategory.AirPurifier] = ["airpurifier.isOn", "airpurifier.percent"],
        [DeviceCategory.Valve] = ["valve.isOpen", "valve.position"],
        [DeviceCategory.Siren] = ["siren.isOn"],
        [DeviceCategory.Humidifier] = ["humidifier.isOn", "humidifier.targetHumidity"],
        [DeviceCategory.WaterHeater] = ["waterheater.isOn", "waterheater.targetTemperature"],
        [DeviceCategory.MediaPlayer] = ["mediaplayer.isOn"],
        [DeviceCategory.EvCharger] = ["evcharger.chargingEnabled"],
    };

    private sealed record Entry(string Key, CapabilityKind Kind, bool Controllable, bool IsCritical, bool? Toggle, bool HasRange);

    [GeneratedRegex(@"\.channels\[\d+\]\.isOn$")]
    private static partial Regex ChannelGang();

    [GeneratedRegex(@"^(outlet|switch)\.channels\[\d+\]\.isOn$")]
    private static partial Regex PowerGang();

    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex Index();

    public static TileSwitchPlan? Resolve(TypedDeviceSummaryResponse device)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (!device.EffectiveAccess.CanControl || device.AvailabilityDescriptor is null)
        {
            return null;
        }

        var entries = Entries(device);
        var choice = device.BasicTilePreferences?.QuickAction ?? "auto";
        var automatic = choice == "auto";

        Entry? primary = null;
        if (choice != "none")
        {
            primary = automatic
                ? ChooseAutomatic(DeviceCategories.Of(device.DeviceType), entries)
                : entries.FirstOrDefault(e => e.Key == choice && IsQuickAction(e));
        }

        List<Entry> driven;
        if (primary is not null)
        {
            if (primary.Kind != CapabilityKind.Toggle)
            {
                return null;
            }

            driven = [primary];
        }
        else if (automatic)
        {
            driven = entries.Where(e => PowerGang().IsMatch(e.Key) && IsQuickAction(e)).ToList();
            if (driven.Count < 2)
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        if (driven.Any(e => e.IsCritical))
        {
            return null;
        }

        return new TileSwitchPlan(
            driven.Select(e => e.Key).ToArray(),
            driven.Any(e => e.Toggle == true),
            driven.Any(e => e.Toggle is not null));
    }

    public static bool CanToggle(TypedDeviceSummaryResponse device) => Resolve(device) is not null;

    public static bool IsEnabled(TypedDeviceSummaryResponse device) => Resolve(device) is { IsReported: true };

    public static DeviceCommand? Build(TypedDeviceSummaryResponse device)
    {
        if (Resolve(device) is not { IsReported: true } plan)
        {
            return null;
        }

        var target = !plan.IsOn;
        return new DeviceCommand(
            device.AvailabilityDescriptor!.DeviceType,
            plan.Keys.Select(key => DeviceCommandValue.Toggle(key, target)).ToArray());
    }

    public static TypedDeviceSummaryResponse Echo(TypedDeviceSummaryResponse device, DeviceCommand command)
    {
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(
            device.CanonicalState ?? new Dictionary<string, CanonicalCapabilityStateValue?>());
        foreach (var value in command.Values.Where(v => v.Kind == CapabilityKind.Toggle))
        {
            state[value.Key] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: value.BoolValue);
        }

        return device with { CanonicalState = state };
    }

    private static List<Entry> Entries(TypedDeviceSummaryResponse device)
    {
        var state = device.CanonicalState;
        bool? ToggleOf(string key) =>
            state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Toggle }
                ? value.Toggle
                : null;

        var entries = new List<Entry>();
        foreach (var capability in device.AvailabilityDescriptor!.Capabilities)
        {
            if (capability.Kind != CapabilityKind.Channel)
            {
                var ranged = capability.Min is double min && double.IsFinite(min) && capability.Max is double max && double.IsFinite(max);
                entries.Add(new Entry(capability.Key, capability.Kind, capability.Controllable, capability.IsCritical,
                    capability.Kind == CapabilityKind.Toggle ? ToggleOf(capability.Key) : null, ranged));
            }
            else if (capability.Key != "scenecontroller.channels")
            {
                foreach (var gang in CanonicalChannels.GetGangs(capability, null))
                {
                    var key = $"{capability.Key}[{gang.Index}].isOn";
                    entries.Add(new Entry(key, CapabilityKind.Toggle, gang.Controllable, capability.IsCritical, ToggleOf(key), false));
                }
            }
        }

        return entries;
    }

    private static bool IsQuickAction(Entry entry)
    {
        if (!entry.Controllable)
        {
            return false;
        }

        return entry.Kind switch
        {
            CapabilityKind.Toggle => ChannelGang().IsMatch(entry.Key)
                ? PowerGang().IsMatch(entry.Key)
                : entry.Key.EndsWith(".isOn", StringComparison.Ordinal) || entry.Key.EndsWith(".isOpen", StringComparison.Ordinal)
                    || entry.Key == "evcharger.chargingEnabled",
            CapabilityKind.Number => entry.HasRange,
            _ => false,
        };
    }

    private static Entry? ChooseAutomatic(DeviceCategory category, List<Entry> entries)
    {
        if (!ActionLists.TryGetValue(category, out var list) || entries.Count(e => ChannelGang().IsMatch(e.Key)) > 1)
        {
            return null;
        }

        foreach (var shape in list)
        {
            var entry = entries.FirstOrDefault(e => Index().Replace(e.Key, "[]") == shape && IsQuickAction(e));
            if (entry is not null)
            {
                return entry;
            }
        }

        return null;
    }
}
