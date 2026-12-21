using Reeve.Contracts;
using Reeve.Contracts.Devices;

namespace Reeve.Mobile.Core.Devices;

public enum DeviceCategory
{
    Unknown,
    Light,
    Switch,
    Outlet,
    Sensor,
    Climate,
    Coordinator,
    Cover,
    Lock,
    Fan,
    SmokeCoDetector,
    GasDetector,
    Valve,
    Siren,
    Humidifier,
    WaterHeater,
    Vacuum,
    MediaPlayer,
    AlarmControlPanel,
    SceneController,
    Camera,
    Chime,
    Appliance,
    AirPurifier,
    Presence,
    EvCharger,
}

public static class DeviceCategories
{
    private static readonly Dictionary<string, DeviceCategory> Lookup = BuildLookup();

    public static DeviceCategory? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Lookup.TryGetValue(value.Trim(), out var category) ? category : null;
    }

    public static DeviceCategory Of(string? deviceType) => Normalize(deviceType) ?? DeviceCategory.Unknown;

    public static DeviceCategory Presented(TypedDeviceSummaryResponse device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var category = Of(device.DeviceType);
        var presents = device.BasicTilePreferences?.PresentsAs;
        if (category is DeviceCategory.Switch or DeviceCategory.Outlet && presents == BasicTilePresentation.Light)
        {
            return DeviceCategory.Light;
        }

        return category is DeviceCategory.Switch && presents == BasicTilePresentation.Outlet ? DeviceCategory.Outlet : category;
    }

    public static string IconKey(DeviceCategory category) => "Icon" + category;

    private static Dictionary<string, DeviceCategory> BuildLookup()
    {
        var map = new Dictionary<string, DeviceCategory>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in Enum.GetValues<DeviceCategory>())
        {
            map[category.ToString()] = category;
        }

        foreach (var alias in new[] { "phone", "car", "wearable", "gpstracker" })
        {
            map[alias] = DeviceCategory.Presence;
        }

        return map;
    }
}

public enum TileTone
{
    None,
    Warn,
    Ok,
    Err,
    Info,
}

public static class TileTones
{
    public static TileTone Resolve(DeviceCategory category, bool on, string? heatingState)
    {
        switch (category)
        {
            case DeviceCategory.Light:
                return on ? TileTone.Warn : TileTone.None;
            case DeviceCategory.Outlet:
            case DeviceCategory.Switch:
            case DeviceCategory.EvCharger:
                return on ? TileTone.Ok : TileTone.None;
            case DeviceCategory.Climate:
                var state = heatingState?.ToLowerInvariant() ?? string.Empty;
                return state switch
                {
                    "heat" or "preheating" => TileTone.Err,
                    "cool" => TileTone.Info,
                    _ => TileTone.None,
                };
            default:
                return TileTone.None;
        }
    }
}
