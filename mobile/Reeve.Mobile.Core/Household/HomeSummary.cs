using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Household;

public enum HomeStatKind
{
    Lights,
    Inside,
    Power,
    Doors,
}

public sealed record HomeStat(HomeStatKind Kind, string Value, string Label, TileTone Tone, string Note = "")
{
    public string AccessibleDescription => Note.Length == 0 ? $"{Label}, {Value}" : $"{Label}, {Note}, {Value}";

    public string IconKey => Kind switch
    {
        HomeStatKind.Lights => "IconLight",
        HomeStatKind.Inside => "IconThermometer",
        HomeStatKind.Power => "IconPower",
        _ => "IconDoor",
    };
}

public static class HomeSummary
{
    private const string ContactOpen = "sensor.contactOpen";

    public static IReadOnlyList<HomeStat> From(IEnumerable<TypedDeviceSummaryResponse> devices) =>
        From(devices, null);

    public static IReadOnlyList<HomeStat> From(IEnumerable<TypedDeviceSummaryResponse> devices, HomeElectricityCount? draw)
    {
        ArgumentNullException.ThrowIfNull(devices);

        var live = devices.Where(device => !DeviceReachability.IsUnreachable(device)).ToList();
        var stats = new List<HomeStat>();

        var lights = live.Where(HomeReadings.IsLight).ToList();
        if (lights.Count > 0)
        {
            var on = lights.Count(HomeReadings.IsLightOn);
            stats.Add(new HomeStat(HomeStatKind.Lights, $"{on} on", "Lights", on > 0 ? TileTone.Warn : TileTone.None));
        }

        if (HomeReadings.Temperature(live) is { } temperature)
        {
            stats.Add(new HomeStat(
                HomeStatKind.Inside,
                CanonicalValueFormatter.Number(temperature.Celsius, "celsius"),
                temperature.FromThermostats ? "Inside" : "Temperature",
                TileTone.Err));
        }

        if (draw is not null && HomeReadings.PowerWatts(live, draw) is { } watts)
        {
            stats.Add(new HomeStat(HomeStatKind.Power, CanonicalValueFormatter.Number(watts, "watt"), "Power now", TileTone.Ok, PowerNote(draw.Basis)));
        }

        var contacts = live.Select(ReadContact).Where(open => open is not null).ToList();
        if (contacts.Count > 0)
        {
            var open = contacts.Count(isOpen => isOpen == true);
            stats.Add(open == 0
                ? new HomeStat(HomeStatKind.Doors, "Closed", "Doors", TileTone.Info)
                : new HomeStat(HomeStatKind.Doors, $"{open} open", "Doors", TileTone.Warn));
        }

        return stats;
    }

    private static string PowerNote(string basis) => basis switch
    {
        HomeElectricityBasis.SubMeters => "incomplete",
        HomeElectricityBasis.AllDevices => "approximate",
        _ => string.Empty,
    };

    private static bool? ReadContact(TypedDeviceSummaryResponse device) =>
        device.CanonicalState is not null &&
        device.CanonicalState.TryGetValue(ContactOpen, out var value) &&
        value is { Kind: CapabilityKind.Toggle, Toggle: bool open }
            ? open
            : null;
}

internal static class HomeReadings
{
    private const string ThermostatTemperature = "climate.currentTemperature";

    private static readonly string[] TemperatureReadingSuffixes = [".temperature", ".currentTemperature"];

    private static readonly HashSet<string> DrawKeys = CanonicalCapabilityCatalog.All.Values
        .SelectMany(descriptors => descriptors)
        .Where(descriptor => descriptor.Kind == CapabilityKind.Number && descriptor.Unit == "watt")
        .Select(descriptor => descriptor.Key)
        .ToHashSet(StringComparer.Ordinal);

    public static bool IsLight(TypedDeviceSummaryResponse device) =>
        DeviceCategories.Presented(device) == DeviceCategory.Light;

    public static bool IsLightOn(TypedDeviceSummaryResponse device) =>
        !DeviceReachability.IsUnreachable(device) && IsLight(device) && DeviceOnState.Evaluate(device).IsOn;

    public static (double Celsius, bool FromThermostats)? Temperature(IEnumerable<TypedDeviceSummaryResponse> devices)
    {
        var readings = devices
            .Where(device => !device.ExcludeFromAverageTemperature)
            .SelectMany(TemperatureReadings)
            .ToList();
        var thermostats = readings.Where(reading => reading.Key == ThermostatTemperature).ToList();
        if (thermostats.Count > 0)
        {
            return (thermostats.Average(reading => reading.Celsius), true);
        }

        return readings.Count > 0 ? (readings.Average(reading => reading.Celsius), false) : null;
    }

    public static double? PowerWatts(IEnumerable<TypedDeviceSummaryResponse> devices, HomeElectricityCount draw)
    {
        var byId = devices.ToDictionary(device => device.Id);
        var counted = draw.Readings
            .GroupBy(reading => reading.DeviceId)
            .Select(group => byId.TryGetValue(group.Key, out var device)
                ? GivenWatts(device, group.Select(reading => reading.Property))
                : null)
            .OfType<double>()
            .ToList();
        return counted.Count > 0 ? counted.Sum() : null;
    }

    public static bool GivesDraw(TypedDeviceSummaryResponse device, string? mainReads)
    {
        var keys = mainReads is not null && DrawKeys.Contains(mainReads) && ReadNumber(device, mainReads) is not null
            ? [mainReads]
            : (IEnumerable<string>)DrawKeys;
        return GivenWatts(device, keys) is not null;
    }

    private static double? GivenWatts(TypedDeviceSummaryResponse device, IEnumerable<string> properties)
    {
        if (DeviceReachability.IsUnreachable(device))
        {
            return null;
        }

        var watts = properties.Select(property => ReadNumber(device, property)).OfType<double>().ToList();
        return watts.Count > 0 && watts.Sum() >= 0 ? watts.Sum() : null;
    }

    private static IEnumerable<(string Key, double Celsius)> TemperatureReadings(TypedDeviceSummaryResponse device)
    {
        foreach (var key in device.CanonicalState?.Keys ?? [])
        {
            if (!ChannelMemberKeys.IsChannelKey(key)
                && TemperatureReadingSuffixes.Any(suffix => key.EndsWith(suffix, StringComparison.Ordinal))
                && ReadNumber(device, key) is { } celsius)
            {
                yield return (key, celsius);
            }
        }
    }

    private static double? ReadNumber(TypedDeviceSummaryResponse device, string key) =>
        device.CanonicalState is not null &&
        device.CanonicalState.TryGetValue(key, out var value) &&
        value is { Kind: CapabilityKind.Number, Number: double number } &&
        double.IsFinite(number)
            ? number
            : null;
}
