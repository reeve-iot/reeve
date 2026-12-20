using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Android;

public readonly record struct SystemControlCommandResult(DeviceCommand? Command, string? ResolvedCapabilityKey)
{
    public static readonly SystemControlCommandResult Refused = new(null, null);
}

public static class SystemControlCommandFactory
{
    public const string BrightnessToggleTemplateId = "brightness_template";

    public const string BrightnessRangeTemplateId = "brightness_range";

    public const string TemperatureTemplateId = "temp_range";

    public const string PositionTemplateId = "position_range";

    public const string ToggleTemplateId = "toggle_template";

    public const string BrightnessRangeFormat = "%.0f";

    public const string TemperatureRangeFormat = "%.1f°C";

    public const string PositionRangeFormat = "%.0f%%";

    public const double VendorBrightnessMax = 255d;

    public static double ToCanonicalBrightnessPercent(double vendorValue) =>
        Math.Round(Math.Clamp(vendorValue, 0d, VendorBrightnessMax) / VendorBrightnessMax * 100d);

    public static int ToVendorBrightness(double? canonicalPercent) =>
        canonicalPercent is double percent
            ? (int)Math.Round(Math.Clamp(percent, 0d, 100d) / 100d * VendorBrightnessMax)
            : 0;

    public static SystemControlCommandResult BuildCanonicalCommand(
        TypedDeviceSummaryResponse summary,
        SystemControlActionRequest request,
        int? channelIndex)
    {
        if (!TryResolveCanonicalDeviceType(summary.DeviceType, out var canonicalType))
        {
            return SystemControlCommandResult.Refused;
        }

        var deviceType = Normalize(summary.DeviceType);

        var value = request.Kind switch
        {
            SystemControlActionKind.Boolean => BuildBooleanValue(deviceType, request.BoolValue, channelIndex),
            SystemControlActionKind.Float => BuildFloatValue(deviceType, request.TemplateId, request.FloatValue),

            _ => null,
        };

        return value is null
            ? SystemControlCommandResult.Refused
            : new SystemControlCommandResult(DeviceCommand.Single(canonicalType, value), value.Key);
    }

    private static DeviceCommandValue? BuildBooleanValue(string deviceType, bool? newState, int? channelIndex)
    {
        if (newState is not bool state)
        {
            return null;
        }

        return deviceType switch
        {
            "light" => DeviceCommandValue.Toggle("light.isOn", state),
            "fan" => DeviceCommandValue.Toggle("fan.isOn", state),
            "airpurifier" => DeviceCommandValue.Toggle("airpurifier.isOn", state),

            "switch" or "outlet" =>
                DeviceControlGangs.ResolveChannelToggleKey(deviceType, channelIndex) is { } channelKey
                    ? DeviceCommandValue.Toggle(channelKey, state)
                    : null,

            "lock" => DeviceCommandValue.Enum(
                "lock.lockState",
                state ? LockStateTokens.Locked : LockStateTokens.Unlocked),

            _ => null,
        };
    }

    private static DeviceCommandValue? BuildFloatValue(string deviceType, string? templateId, float? newValue)
    {
        if (newValue is not float value)
        {
            return null;
        }

        return (deviceType, templateId) switch
        {
            ("light", BrightnessRangeTemplateId) =>
                DeviceCommandValue.Number("light.brightness", ToCanonicalBrightnessPercent(value)),

            ("climate", TemperatureTemplateId) =>
                DeviceCommandValue.Number("climate.targetTemperature", Math.Round((double)value, 1)),

            ("cover", PositionTemplateId) =>
                DeviceCommandValue.Number("cover.position", Math.Round((double)value)),

            _ => null,
        };
    }

    private static bool TryResolveCanonicalDeviceType(string? deviceType, out DeviceType canonical)
    {
        canonical = Normalize(deviceType) switch
        {
            "light" => DeviceType.Light,
            "switch" => DeviceType.Switch,
            "outlet" => DeviceType.Outlet,
            "climate" => DeviceType.Climate,
            "fan" => DeviceType.Fan,
            "airpurifier" => DeviceType.AirPurifier,
            "lock" => DeviceType.Lock,
            "cover" => DeviceType.Cover,
            _ => DeviceType.Unknown,
        };

        return canonical != DeviceType.Unknown;
    }

    private static string Normalize(string? deviceType) => deviceType?.Trim().ToLowerInvariant() ?? string.Empty;
}
