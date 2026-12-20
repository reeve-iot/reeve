using System.Globalization;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Android;

public static class SystemControlProjection
{
    private static readonly HashSet<DeviceType> PublishableTypes =
    [
        DeviceType.Light,
        DeviceType.Switch,
        DeviceType.Outlet,
        DeviceType.Climate,
        DeviceType.Fan,
        DeviceType.AirPurifier,
        DeviceType.Lock,
        DeviceType.Cover,
    ];

    private static readonly HashSet<DeviceType> LockScreenOperableTypes =
    [
        DeviceType.Light,
        DeviceType.Switch,
        DeviceType.Outlet,
        DeviceType.Fan,
        DeviceType.AirPurifier,
        DeviceType.Cover,
    ];

    private static readonly HashSet<string> LockScreenOperableCoverClasses =
        new(StringComparer.OrdinalIgnoreCase)
        {
            CoverDeviceClassTokens.Blind,
            CoverDeviceClassTokens.Curtain,
            CoverDeviceClassTokens.Shade,
        };

    private const string StructureMarker = " (Reeve)";

    private const string BrightnessTemplateId = "brightness_range";
    private const string TemperatureTemplateId = "temp_range";
    private const string PositionTemplateId = "position_range";

    private const string BrightnessFormat = "%.0f";
    private const string TemperatureFormat = "%.1f°C";
    private const string PositionFormat = "%.0f%%";

    private const float BrightnessMin = 0f;
    private const float BrightnessMax = 255f;
    private const double BrightnessStep = 1d;

    private const double TemperatureMinFallback = 5d;
    private const double TemperatureMaxFallback = 30d;
    private const double TemperatureStepFallback = 0.5d;
    private const double PositionMinFallback = 0d;
    private const double PositionMaxFallback = 100d;
    private const double PositionStepFallback = 1d;

    public static IReadOnlyList<SystemControlDescriptor> Project(
        TypedDeviceSummaryResponse device,
        string? houseName)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (!TryResolvePublishableType(device.DeviceType, out var type))
        {
            return [];
        }

        var token = TypeToken(type);
        var structure = FormatStructure(houseName);
        var zone = Trimmed(device.RoomName);
        var descriptor = device.AvailabilityDescriptor;
        var state = device.CanonicalState;
        var availability = ResolveAvailabilityStatus(device);

        if (type is DeviceType.Switch or DeviceType.Outlet)
        {
            return DeviceControlGangs
                .Resolve(device.Id, token, device.FriendlyName, device.RoomName, descriptor, state)
                .Where(gang => ChannelCommandability.IsCommandableChannel(device.IsControllable, gang.Controllable))
                .Select(gang =>
                    BuildGangControl(device, type, token, gang, structure, zone, availability, descriptor, state))
                .ToArray();
        }

        return [BuildDeviceControl(device, type, token, structure, zone, availability, descriptor, state)];
    }


    private static SystemControlDescriptor BuildGangControl(
        TypedDeviceSummaryResponse device,
        DeviceType type,
        string token,
        DeviceControlGang gang,
        string? structure,
        string? zone,
        SystemControlStatus availability,
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        var gangKey = DeviceControlGangs.ResolveChannelToggleKey(token, gang.Index)
            ?? $"{token}.channels[{gang.Index}].isOn";

        var critical = IsFlaggedCritical(descriptor, gangKey) || IsFlaggedCritical(descriptor, $"{token}.channels");
        string[] criticalKeys = critical ? [gangKey] : [];

        var status = availability;
        return new SystemControlDescriptor(
            ControlId: gang.ControlId,
            Title: gang.Title,
            Subtitle: gang.Subtitle,
            Structure: structure,
            Zone: zone,
            DeviceTypeToken: token,
            TemplateKind: SystemControlTemplateKind.Toggle,
            Range: null,
            IsOn: gang.IsOn,
            StatusText: StatusTextFor(status, type, null, DeviceReachability.ReportsOffline(device)),
            AuthRequired: ResolveAuthRequired(type, criticalKeys, state),
            Status: status,
            CriticalCapabilityKeys: criticalKeys,
            CapturedAtUtc: device.CapturedAtUtc);
    }


    private static SystemControlDescriptor BuildDeviceControl(
        TypedDeviceSummaryResponse device,
        DeviceType type,
        string token,
        string? structure,
        string? zone,
        SystemControlStatus availability,
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        bool? toggle = null;
        SystemControlRange? range = null;
        string? valueStatusText = null;
        var commandKeys = new List<string>(2);

        switch (type)
        {
            case DeviceType.Light:
                toggle = ReadToggle(state, "light.isOn");
                range = BuildBrightnessRange(ReadNumber(state, "light.brightness"));
                commandKeys.Add("light.isOn");
                commandKeys.Add("light.brightness");
                break;

            case DeviceType.Fan:
                toggle = ReadToggle(state, "fan.isOn");
                commandKeys.Add("fan.isOn");
                break;

            case DeviceType.AirPurifier:
                toggle = ReadToggle(state, "airpurifier.isOn");
                commandKeys.Add("airpurifier.isOn");
                break;

            case DeviceType.Lock:
                var lockState = ReadEnumToken(state, "lock.lockState");
                toggle = lockState is null ? null : string.Equals(lockState, "locked", StringComparison.OrdinalIgnoreCase);
                commandKeys.Add("lock.lockState");
                break;

            case DeviceType.Climate:
                range = BuildDeclaredRange(
                    descriptor,
                    "climate.targetTemperature",
                    TemperatureTemplateId,
                    ReadNumber(state, "climate.targetTemperature"),
                    TemperatureMinFallback,
                    TemperatureMaxFallback,
                    TemperatureStepFallback,
                    TemperatureFormat);
                valueStatusText = FormatCelsius(ReadNumber(state, "climate.currentTemperature"));
                commandKeys.Add("climate.targetTemperature");
                break;

            case DeviceType.Cover:
                range = BuildDeclaredRange(
                    descriptor,
                    "cover.position",
                    PositionTemplateId,
                    ReadNumber(state, "cover.position"),
                    PositionMinFallback,
                    PositionMaxFallback,
                    PositionStepFallback,
                    PositionFormat);
                commandKeys.Add("cover.position");
                break;
        }

        var kind = ResolveTemplateKind(type, toggle, range);
        if (kind is SystemControlTemplateKind.Toggle or SystemControlTemplateKind.None)
        {
            range = null;
        }

        var criticalKeys = commandKeys.Where(key => descriptor is null || IsFlaggedCritical(descriptor, key)).ToArray();

        var stateKnown = type is DeviceType.Climate or DeviceType.Cover ? range is not null : toggle is not null;
        var status = availability == SystemControlStatus.Ok && !stateKnown
            ? SystemControlStatus.Unknown
            : availability;

        var statusText = StatusTextFor(status, type, valueStatusText, DeviceReachability.ReportsOffline(device));

        return new SystemControlDescriptor(
            ControlId: device.Id.ToString(),
            Title: device.FriendlyName,
            Subtitle: device.RoomName ?? string.Empty,
            Structure: structure,
            Zone: zone,
            DeviceTypeToken: token,
            TemplateKind: kind,
            Range: range,
            IsOn: toggle ?? false,
            StatusText: statusText,
            AuthRequired: ResolveAuthRequired(type, criticalKeys, state),
            Status: status,
            CriticalCapabilityKeys: criticalKeys,
            CapturedAtUtc: device.CapturedAtUtc);
    }

    private static SystemControlTemplateKind ResolveTemplateKind(
        DeviceType type,
        bool? toggle,
        SystemControlRange? range) => type switch
        {
            DeviceType.Climate or DeviceType.Cover =>
                range is null ? SystemControlTemplateKind.None : SystemControlTemplateKind.Range,

            _ => (toggle, range) switch
            {
                (not null, not null) => SystemControlTemplateKind.ToggleRange,
                (not null, null) => SystemControlTemplateKind.Toggle,
                (null, not null) => SystemControlTemplateKind.ToggleRange,
                (null, null) => type == DeviceType.Light
                    ? SystemControlTemplateKind.None
                    : SystemControlTemplateKind.Toggle,
            },
        };

    private static bool ResolveAuthRequired(
        DeviceType type,
        IReadOnlyList<string> criticalKeys,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state) =>
        criticalKeys.Count > 0 || !IsLockScreenOperable(type, state);

    private static bool IsLockScreenOperable(
        DeviceType type,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state) =>
        LockScreenOperableTypes.Contains(type) &&
        (type != DeviceType.Cover || IsLockScreenOperableCover(state));

    private static bool IsLockScreenOperableCover(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state) =>
        Trimmed(ReadEnumToken(state, "cover.deviceClass")) is string deviceClass &&
        LockScreenOperableCoverClasses.Contains(deviceClass);


    private static SystemControlRange? BuildBrightnessRange(double? brightnessPercent)
    {
        if (brightnessPercent is not double percent || !double.IsFinite(percent))
        {
            return null;
        }

        var vendor = Math.Round(Math.Clamp(percent, 0d, 100d) / 100d * 255d);
        return BuildRange(
            BrightnessTemplateId, BrightnessMin, BrightnessMax, vendor, null, BrightnessStep, BrightnessFormat);
    }

    private static SystemControlRange? BuildDeclaredRange(
        CapabilityAvailabilityDescriptor? descriptor,
        string capabilityKey,
        string templateId,
        double? value,
        double minFallback,
        double maxFallback,
        double stepFallback,
        string format)
    {
        var capability = FindCapability(descriptor, capabilityKey);
        if (!TryResolveBound(capability?.Min, minFallback, out var min) ||
            !TryResolveBound(capability?.Max, maxFallback, out var max))
        {
            return null;
        }

        return BuildRange(templateId, min, max, value, capability?.Step, stepFallback, format);
    }

    private static SystemControlRange? BuildRange(
        string templateId,
        float min,
        float max,
        double? value,
        double? declaredStep,
        double stepFallback,
        string format)
    {
        if (value is not double raw || !double.IsFinite(raw))
        {
            return null;
        }

        var current = (float)raw;
        if (!float.IsFinite(current) || min > max)
        {
            return null;
        }

        current = Math.Clamp(current, min, max);
        var step = ResolveStep(declaredStep, stepFallback, min, max);

        return SystemControlRange.TryCreate(templateId, min, max, current, step, format);
    }

    private static bool TryResolveBound(double? declared, double fallback, out float bound)
    {
        bound = 0f;

        var candidate = fallback;
        if (declared is double value)
        {
            if (!double.IsFinite(value))
            {
                return false;
            }

            candidate = value;
        }

        var narrowed = (float)candidate;
        if (!float.IsFinite(narrowed))
        {
            return false;
        }

        bound = narrowed;
        return true;
    }

    private static float ResolveStep(double? declaredStep, double stepFallback, float min, float max)
    {
        var candidate = declaredStep is double declared && double.IsFinite(declared) && declared > 0d
            ? declared
            : stepFallback;

        var narrowed = (float)candidate;
        return float.IsFinite(narrowed) && narrowed > 0f ? narrowed : SmallestPositiveStep(min, max);
    }

    private static float SmallestPositiveStep(float min, float max)
    {
        var magnitude = MathF.Max(MathF.Abs(min), MathF.Abs(max));
        if (!float.IsFinite(magnitude) || magnitude == 0f)
        {
            return float.Epsilon;
        }

        var ulp = MathF.BitIncrement(magnitude) - magnitude;
        return float.IsFinite(ulp) && ulp > 0f ? ulp : float.Epsilon;
    }


    private static bool IsFlaggedCritical(CapabilityAvailabilityDescriptor? descriptor, string key) =>
        FindCapability(descriptor, key)?.IsCritical ?? false;

    private static CapabilityAvailability? FindCapability(CapabilityAvailabilityDescriptor? descriptor, string key) =>
        descriptor?.Capabilities.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase));


    private static SystemControlStatus ResolveAvailabilityStatus(TypedDeviceSummaryResponse device)
    {
        if (DeviceReachability.IsUnreachable(device))
        {
            return SystemControlStatus.Disabled;
        }

        return Matches(device.Availability, "online") ? SystemControlStatus.Ok : SystemControlStatus.Unknown;
    }

    private static string? StatusTextFor(SystemControlStatus status, DeviceType type, string? okText, bool reportsOffline) => status switch
    {
        SystemControlStatus.Disabled => reportsOffline ? "Offline" : "Unavailable",
        SystemControlStatus.Unknown => UnknownStateText(type),
        _ => okText,
    };

    private static string UnknownStateText(DeviceType type) => type switch
    {
        DeviceType.Climate => "Setpoint unavailable",
        DeviceType.Cover => "Position unavailable",
        _ => "Status unknown",
    };

    private static string? FormatCelsius(double? celsius) =>
        celsius is double value && double.IsFinite(value)
            ? value.ToString("0.#", CultureInfo.InvariantCulture) + "°C"
            : null;

    private static CanonicalCapabilityStateValue? Read(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        string key) => state is not null && state.TryGetValue(key, out var value) ? value : null;

    private static bool? ReadToggle(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key) =>
        Read(state, key) is { Kind: CapabilityKind.Toggle } value ? value.Toggle : null;

    private static double? ReadNumber(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key) =>
        Read(state, key) is { Kind: CapabilityKind.Number } value ? value.Number : null;

    private static string? ReadEnumToken(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key) =>
        Read(state, key) is { Kind: CapabilityKind.Enum } value ? value.Text : null;


    private static bool TryResolvePublishableType(string? deviceType, out DeviceType type)
    {
        type = DeviceType.Unknown;

        var token = deviceType?.Trim();
        if (string.IsNullOrEmpty(token) || !char.IsLetter(token[0]))
        {
            return false;
        }

        return Enum.TryParse(token, ignoreCase: true, out type) && PublishableTypes.Contains(type);
    }

    private static string TypeToken(DeviceType type) => type.ToString().ToLowerInvariant();

    private static string? FormatStructure(string? houseName)
    {
        var trimmed = Trimmed(houseName);
        return trimmed is null ? null : trimmed + StructureMarker;
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool Matches(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
