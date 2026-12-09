using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Core.ViewModels.Climate;

public static class ClimateKeys
{
    public const string Target = "climate.targetTemperature";
    public const string Current = "climate.currentTemperature";
    public const string Mode = "climate.mode";
    public const string Running = "climate.runningState";
    public const string Fan = "climate.fanMode";
    public const string Swing = "climate.swingMode";
    public const string SwingHorizontal = "climate.swingHorizontalMode";
    public const string Preset = "climate.preset";
    public const string HeatingSetpoint = "climate.heatingSetpoint";
    public const string CoolingSetpoint = "climate.coolingSetpoint";
    public const string TargetHumidity = "climate.targetHumidity";
    public const string CurrentHumidity = "climate.currentHumidity";
    public const string BatteryLevel = "climate.batteryLevel";
    public const string BatteryLow = "climate.batteryLow";
    public const string Position = "climate.position";
}

public enum ClimateTint
{
    Neutral,
    Off,
    Heat,
    Cool,
}

public sealed record ClimateSetpointSpec(
    string Key,
    double Min,
    double Max,
    double Step,
    string? Unit,
    bool IsControllable,
    bool IsCritical = false,
    string Title = "");

public sealed record ClimateOptionSpec(string Token, string Display, string? GlyphKey);

public sealed record ClimateChoiceSpec(
    string Key,
    string Title,
    CapabilityKind Kind,
    IReadOnlyList<ClimateOptionSpec> Options,
    bool IsControllable,
    bool IsCritical = false);

public sealed class ClimateSurface
{
    public ClimateSurface(
        ClimateSetpointSpec? setpoint,
        ClimateChoiceSpec? mode,
        IReadOnlyList<ClimateChoiceSpec> extras,
        IReadOnlyList<ClimateSetpointSpec>? numbers = null)
    {
        Setpoint = setpoint;
        Mode = mode;
        Extras = extras;
        Numbers = numbers ?? [];
        Signature = string.Join(
            '|',
            Describe(setpoint),
            string.Join('|', Numbers.Select(number => Describe(number))),
            Describe(mode),
            string.Join('|', extras.Select(extra => Describe(extra))));
    }

    public ClimateSetpointSpec? Setpoint { get; }

    public IReadOnlyList<ClimateSetpointSpec> Numbers { get; }

    public ClimateChoiceSpec? Mode { get; }

    public IReadOnlyList<ClimateChoiceSpec> Extras { get; }

    public string Signature { get; }

    public bool HasCriticalPart =>
        Setpoint is { IsCritical: true, IsControllable: true }
        || Numbers.Any(number => number is { IsCritical: true, IsControllable: true })
        || Mode is { IsCritical: true, IsControllable: true }
        || Extras.Any(extra => extra is { IsCritical: true, IsControllable: true });

    private static string Describe(ClimateSetpointSpec? number) => number is null
        ? "-"
        : $"{number.Key}:{number.Min}:{number.Max}:{number.Step}:{number.Unit}:{number.IsControllable}:{number.IsCritical}";

    private static string Describe(ClimateChoiceSpec? choice) => choice is null
        ? "-"
        : $"{choice.Key}:{choice.Kind}:{choice.IsControllable}:{choice.IsCritical}:{string.Join(',', choice.Options.Select(option => option.Token))}";
}

public sealed record ClimateReport(
    double? Target,
    IReadOnlyDictionary<string, string> Tokens,
    string? CurrentText,
    string? ReadOnlyTargetText,
    string? Badge,
    ClimateTint Tint,
    IReadOnlyDictionary<string, double>? Numbers = null,
    string? ReadingsText = null);

public sealed record ClimateSheetView(ClimateSurface Surface, ClimateReport Report);

public static class ClimateSheetProjection
{
    private const string PercentUnit = "percent";

    private static readonly string[] ExtraKeys = [ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset];
    private static readonly string[] NumberKeys = [ClimateKeys.HeatingSetpoint, ClimateKeys.CoolingSetpoint, ClimateKeys.TargetHumidity];

    public static bool Applies(CapabilityAvailabilityDescriptor? descriptor) =>
        descriptor is { DeviceType: DeviceType.Climate }
        && descriptor.Capabilities.Any(capability => capability.Controllable && IsOffered(capability.Key));

    public static ClimateSheetView From(
        TypedDeviceDetailResponse detail,
        IEnumerable<DeviceControlRow> controls,
        DeviceSheetHeader header,
        ViewMode viewMode = ViewMode.Basic)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(header);

        var capabilities = detail.AvailabilityDescriptor?.Capabilities ?? [];
        var state = detail.CanonicalState;
        var canControl = detail.EffectiveAccess.CanControl;
        var rows = controls.ToArray();

        var setpoint = SetpointOf(rows, capabilities);
        var readOnlyTarget = setpoint is null && capabilities.FirstOrDefault(c => IsKey(c.Key, ClimateKeys.Target)) is { } target
            && ReadNumber(state, ClimateKeys.Target) is double shownTarget
                ? CanonicalValueFormatter.Number(shownTarget, target.Unit ?? "celsius")
                : null;

        var numbers = NumberKeys
            .Select(key => NumberOf(rows, capabilities, canControl, key))
            .OfType<ClimateSetpointSpec>()
            .ToArray();
        var numberValues = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var number in numbers)
        {
            if (ReadNumber(state, number.Key) is double value)
            {
                numberValues[number.Key] = value;
            }
        }

        var mode = ChoiceOf(capabilities, state, canControl, ClimateKeys.Mode, "Mode", offerReadOnly: false);
        var extras = ExtraKeys
            .Select(key => ChoiceOf(capabilities, state, canControl, key, TitleOf(key), offerReadOnly: true))
            .OfType<ClimateChoiceSpec>()
            .ToArray();

        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { ClimateKeys.Mode, ClimateKeys.Running }.Concat(ExtraKeys))
        {
            if (capabilities.Any(c => IsKey(c.Key, key)) && ReadToken(state, key) is { } token)
            {
                tokens[key] = token;
            }
        }

        tokens.TryGetValue(ClimateKeys.Mode, out var modeToken);
        tokens.TryGetValue(ClimateKeys.Running, out var running);

        var currentCapability = capabilities.FirstOrDefault(c => IsKey(c.Key, ClimateKeys.Current));
        var current = currentCapability is not null && ReadNumber(state, ClimateKeys.Current) is double now
            ? "Now " + CanonicalValueFormatter.Number(now, currentCapability.Unit ?? "celsius")
            : null;

        var report = new ClimateReport(
            setpoint is null ? null : ReadNumber(state, ClimateKeys.Target),
            tokens,
            current,
            readOnlyTarget,
            header.IsOffline ? null : ClimateWords.Badge(modeToken, running),
            TintOf(header, modeToken),
            numberValues,
            ReadingsOf(capabilities, state, viewMode));

        return new ClimateSheetView(new ClimateSurface(setpoint, mode, extras, numbers), report);
    }

    private static ClimateTint TintOf(DeviceSheetHeader header, string? mode)
    {
        if (header.IsOffline || ClimateWords.IsOff(mode))
        {
            return ClimateTint.Off;
        }

        return header.Tone switch
        {
            TileTone.Err => ClimateTint.Heat,
            TileTone.Info => ClimateTint.Cool,
            _ => ClimateTint.Neutral,
        };
    }

    private static ClimateSetpointSpec? SetpointOf(IReadOnlyList<DeviceControlRow> controls, IReadOnlyList<CapabilityAvailability> capabilities)
    {
        var row = controls.OfType<NumberControlRow>().FirstOrDefault(r => IsKey(r.Key, ClimateKeys.Target));
        return row is { HasRange: true } ? SpecOf(row, string.Empty, IsCriticalKey(capabilities, row.Key)) : null;
    }

    private static ClimateSetpointSpec? NumberOf(
        IReadOnlyList<DeviceControlRow> controls,
        IReadOnlyList<CapabilityAvailability> capabilities,
        bool canControl,
        string key)
    {
        var capability = capabilities.FirstOrDefault(c => IsKey(c.Key, key));
        if (capability is null || capability.Kind != CapabilityKind.Number)
        {
            return null;
        }

        var title = string.IsNullOrWhiteSpace(capability.Label) ? NumberTitleOf(key) : capability.Label;
        var row = controls.OfType<NumberControlRow>().FirstOrDefault(r => IsKey(r.Key, key));
        if (row is { HasRange: true })
        {
            return SpecOf(row, title, capability.IsCritical) with { IsControllable = row.IsControllable && canControl };
        }

        return new ClimateSetpointSpec(capability.Key, 0, 0, DialGeometry.DefaultStep, capability.Unit, false, capability.IsCritical, title);
    }

    private static ClimateSetpointSpec SpecOf(NumberControlRow row, string title, bool critical)
    {
        var step = row.Step is > 0
            ? row.Step.Value
            : row.Unit == PercentUnit ? 1d : DialGeometry.DefaultStep;
        return new ClimateSetpointSpec(row.Key, row.Minimum, row.Maximum, step, row.Unit, row.IsControllable, critical, title);
    }

    private static bool IsCriticalKey(IReadOnlyList<CapabilityAvailability> capabilities, string key) =>
        capabilities.Any(c => c.IsCritical && IsKey(c.Key, key));

    private static string? ReadingsOf(
        IReadOnlyList<CapabilityAvailability> capabilities,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        ViewMode viewMode)
    {
        var parts = new List<string>();

        if (capabilities.FirstOrDefault(c => IsKey(c.Key, ClimateKeys.CurrentHumidity)) is { } humidity
            && ReadNumber(state, ClimateKeys.CurrentHumidity) is double humidityNow)
        {
            parts.Add("Humidity " + CanonicalValueFormatter.Number(humidityNow, humidity.Unit ?? PercentUnit));
        }

        var low = capabilities.Any(c => IsKey(c.Key, ClimateKeys.BatteryLow)) && ReadFlag(state, ClimateKeys.BatteryLow) == true;
        if (capabilities.FirstOrDefault(c => IsKey(c.Key, ClimateKeys.BatteryLevel)) is { } battery
            && ReadNumber(state, ClimateKeys.BatteryLevel) is double level)
        {
            parts.Add("Battery " + CanonicalValueFormatter.Number(level, battery.Unit ?? PercentUnit) + (low ? " (low)" : string.Empty));
        }
        else if (low)
        {
            parts.Add("Battery low");
        }

        if (viewMode == ViewMode.Advanced
            && capabilities.FirstOrDefault(c => IsKey(c.Key, ClimateKeys.Position)) is { } position
            && ReadNumber(state, ClimateKeys.Position) is double opening)
        {
            parts.Add("Valve " + CanonicalValueFormatter.Number(opening, position.Unit ?? PercentUnit));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static ClimateChoiceSpec? ChoiceOf(
        IReadOnlyList<CapabilityAvailability> capabilities,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        bool canControl,
        string key,
        string title,
        bool offerReadOnly)
    {
        var capability = capabilities.FirstOrDefault(c => IsKey(c.Key, key));
        if (capability is null || capability.Kind is not (CapabilityKind.Enum or CapabilityKind.OpenEnum))
        {
            return null;
        }

        var tokens = capability.AllowedTokens ?? [];
        var options = tokens
            .Select(token => new ClimateOptionSpec(token, key == ClimateKeys.Mode ? ClimateWords.Mode(token) : CanonicalValueFormatter.Token(token, token), key == ClimateKeys.Mode ? ModeGlyph(token) : null))
            .ToArray();

        if (options.Length == 0 && !(offerReadOnly && ReadToken(state, key) is not null))
        {
            return null;
        }

        return new ClimateChoiceSpec(key, title, capability.Kind, options, capability.Controllable && canControl && options.Length > 0, capability.IsCritical);
    }

    private static bool IsOffered(string key) =>
        IsKey(key, ClimateKeys.Target) || IsKey(key, ClimateKeys.Mode) || ExtraKeys.Any(extra => IsKey(key, extra)) || NumberKeys.Any(number => IsKey(key, number));

    private static bool IsKey(string candidate, string key) => string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase);

    private static string TitleOf(string key) => key switch
    {
        ClimateKeys.Fan => "Fan",
        ClimateKeys.Swing => "Swing",
        ClimateKeys.SwingHorizontal => "Horizontal swing",
        _ => "Preset",
    };

    private static string NumberTitleOf(string key) => key switch
    {
        ClimateKeys.HeatingSetpoint => "Heating setpoint",
        ClimateKeys.CoolingSetpoint => "Cooling setpoint",
        _ => "Target humidity",
    };

    private static string? ModeGlyph(string token) => token.ToLowerInvariant() switch
    {
        "system_off" or "off" => "IconPowerOff",
        "heat" => "IconModeHeat",
        "cool" => "IconModeCool",
        "dry" => "IconModeDry",
        "fan_only" or "fan" => "IconModeFan",
        "auto" or "heat_cool" => "IconModeAuto",
        _ => null,
    };

    private static double? ReadNumber(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key) =>
        state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Number, Number: double number }
            ? number
            : null;

    private static bool? ReadFlag(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key) =>
        state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Toggle, Toggle: bool flag }
            ? flag
            : null;

    private static string? ReadToken(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key) =>
        state is not null && state.TryGetValue(key, out var value)
        && value is { Kind: CapabilityKind.Enum or CapabilityKind.OpenEnum, Text: { Length: > 0 } text }
            ? text
            : null;
}
