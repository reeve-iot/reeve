using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Canonical model of a (single- or multi-gang) wall <b>switch</b>.</summary>
public sealed record SwitchDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    IReadOnlyList<SwitchChannel> Channels,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? Backlight = null,
    [property: CanonicalEnum(typeof(PowerOnBehaviorTokens)), CanonicalRole(CapabilityRole.Setting)] string? PowerOnBehavior = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalEnum(typeof(ChildLockTokens)), CanonicalRole(CapabilityRole.Setting)] string? ChildLock = null,
    [property: CanonicalOpenEnum, CanonicalRole(CapabilityRole.Setting)] string? IndicatorMode = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Switch, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a dimmable / colour-capable <b>light</b>.</summary>
public sealed record LightDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? Brightness = null,
    [property: CanonicalUnit(CanonicalUnits.Kelvin), Range(1000, 12000)] int? ColorTemperature = null,
    ColorValue? Color = null,
    [property: CanonicalOpenEnum] string? Effect = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalUnit(CanonicalUnits.Second), Range(0, 300), CanonicalRole(CapabilityRole.Setting)] double? Transition = null,
    [property: CanonicalOpenEnum] string? ColorMode = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Light, Online, LastUpdateUtc, UnmappedProperties)
{
    /// <summary>Speed of the running effect, 0–100 %.</summary>
    [CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalStep(1)]
    public int? EffectSpeed { get; init; }

    /// <summary>Whether the light's own microphone music mode is running.</summary>
    public bool? MusicMode { get; init; }

    /// <summary>Which music effect is selected; the driver supplies the option list.</summary>
    [CanonicalOpenEnum] public string? MusicEffect { get; init; }
}

/// <summary>Canonical model of a (single- or multi-gang) metered <b>outlet</b> / smart plug. <c>Channels</c>
/// is a typed <see cref="OutletChannel"/> list, each with its own <c>IsOn</c> and optional <see cref="PowerSpec"/>.</summary>
public sealed record OutletDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    IReadOnlyList<OutletChannel> Channels,
    PowerSpec? Power = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? Backlight = null,
    [property: CanonicalEnum(typeof(PowerOnBehaviorTokens)), CanonicalRole(CapabilityRole.Setting)] string? PowerOnBehavior = null,
    [property: CanonicalEnum(typeof(ChildLockTokens)), CanonicalRole(CapabilityRole.Setting)] string? ChildLock = null,
    [property: CanonicalOpenEnum, CanonicalRole(CapabilityRole.Setting)] string? IndicatorMode = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Outlet, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a read-only environmental <b>sensor</b>; every member is a read-only measurement.</summary>
public sealed record SensorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? Temperature = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] double? Humidity = null,
    [property: CanonicalUnit(CanonicalUnits.Lux)] double? Illuminance = null,
    [property: CanonicalUnit(CanonicalUnits.Hectopascal)] double? Pressure = null,
    bool? MotionDetected = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    [property: CanonicalUnit(CanonicalUnits.LinkQuality), Range(0, 255), CanonicalRole(CapabilityRole.Diagnostic)] int? LinkQuality = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    bool? ContactOpen = null,
    [property: CanonicalUnit(CanonicalUnits.PartsPerMillion)] double? Co2 = null,
    [property: CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)] double? Voc = null,
    [property: CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)] double? Pm1 = null,
    [property: CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)] double? Pm25 = null,
    [property: CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)] double? Pm10 = null,
    [property: CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)] double? Formaldehyde = null,
    [property: CanonicalUnit(CanonicalUnits.Index)] double? AirQualityIndex = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] double? SoilMoisture = null,
    [property: CanonicalUnit(CanonicalUnits.Decibel)] double? Noise = null,
    [property: CanonicalUnit(CanonicalUnits.Index)] double? UvIndex = null,
    [property: CanonicalUnit(CanonicalUnits.Watt)] double? Power = null,
    [property: CanonicalUnit(CanonicalUnits.WattHour)] double? Energy = null,
    [property: CanonicalUnit(CanonicalUnits.Volt), CanonicalRole(CapabilityRole.Diagnostic)] double? Voltage = null,
    [property: CanonicalUnit(CanonicalUnits.Ampere)] double? Current = null,
    bool? OccupancyDetected = null,
    bool? PresenceDetected = null,
    bool? LeakDetected = null,
    bool? VibrationDetected = null,
    bool? TamperDetected = null,
    bool? GasDetected = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Sensor, Online, LastUpdateUtc, UnmappedProperties)
{
    /// <summary>Volumetric flow rate, m³/h.</summary>
    [CanonicalUnit(CanonicalUnits.CubicMeterPerHour)]
    public double? Flow { get; init; }

    /// <summary>Carbon monoxide concentration, ppm.</summary>
    [CanonicalUnit(CanonicalUnits.PartsPerMillion)]
    public double? CarbonMonoxide { get; init; }

    /// <summary>Nitrogen dioxide concentration, µg/m³.</summary>
    [CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)]
    public double? NitrogenDioxide { get; init; }

    /// <summary>Ozone concentration, µg/m³.</summary>
    [CanonicalUnit(CanonicalUnits.MicrogramPerCubicMeter)]
    public double? Ozone { get; init; }

    /// <summary>Radon activity concentration, Bq/m³.</summary>
    [CanonicalUnit(CanonicalUnits.BecquerelPerCubicMeter)]
    public double? Radon { get; init; }
}

/// <summary>Canonical model of a thermostat / TRV / HVAC <b>climate</b> controller. <c>HeatingSetpoint</c>/
/// <c>CoolingSetpoint</c> are dual-mode active targets, distinct from the settable <c>SetpointMin</c>/<c>SetpointMax</c> bounds.</summary>
public sealed record ClimateDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? CurrentTemperature = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? TargetTemperature = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius), CanonicalRole(CapabilityRole.Setting)] double? SetpointMin = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius), CanonicalRole(CapabilityRole.Setting)] double? SetpointMax = null,
    [property: CanonicalEnum(typeof(ClimateModeTokens))] string? Mode = null,
    [property: CanonicalEnum(typeof(ClimateRunningStateTokens))] string? RunningState = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius), CanonicalRole(CapabilityRole.Setting)] double? LocalTemperatureCalibration = null,
    [property: CanonicalEnum(typeof(ClimatePresetTokens))] string? Preset = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] double? Position = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    [property: CanonicalRole(CapabilityRole.Setting)] string? WorkdaysSchedule = null,
    [property: CanonicalRole(CapabilityRole.Setting)] string? HolidaysSchedule = null,
    [property: CanonicalEnum(typeof(ChildLockTokens)), CanonicalRole(CapabilityRole.Setting)] string? ChildLock = null,
    [property: CanonicalEnum(typeof(EnabledDisabledTokens))] string? AwayMode = null,
    [property: CanonicalEnum(typeof(EnabledDisabledTokens)), CanonicalRole(CapabilityRole.Setting)] string? AutoLock = null,
    [property: CanonicalEnum(typeof(EnabledDisabledTokens)), CanonicalRole(CapabilityRole.Setting)] string? WindowDetection = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius), CanonicalRole(CapabilityRole.Setting)] double? EcoTemperature = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius), CanonicalRole(CapabilityRole.Setting)] double? ComfortTemperature = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius), CanonicalRole(CapabilityRole.Setting)] double? AwayPresetTemperature = null,
    [property: CanonicalUnit(CanonicalUnits.Minute), CanonicalRole(CapabilityRole.Setting)] double? BoostTime = null,
    [property: CanonicalUnit(CanonicalUnits.Day), CanonicalRole(CapabilityRole.Setting)] double? AwayPresetDays = null,
    [property: CanonicalEnum(typeof(ScheduleWeekTokens)), CanonicalRole(CapabilityRole.Setting)] string? Week = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? HeatingSetpoint = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? CoolingSetpoint = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] double? CurrentHumidity = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] double? TargetHumidity = null,
    [property: CanonicalEnum(typeof(ClimateFanModeTokens))] string? FanMode = null,
    [property: CanonicalEnum(typeof(ClimateSwingModeTokens))] string? SwingMode = null,
    [property: CanonicalEnum(typeof(ClimateSwingModeTokens))] string? SwingHorizontalMode = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Climate, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a blind / shade / curtain / garage <b>cover</b>.</summary>
public sealed record CoverDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? Position,
    [property: CanonicalEnum(typeof(CoverStateTokens)),
        CanonicalCommand(RestingTokens = [CoverStateTokens.Open, CoverStateTokens.Close], SupersededBy = "Position")] string? State = null,
    [property: CanonicalCommand] bool? Moving = null,
    [property: CanonicalUnit(CanonicalUnits.Degree), Range(0, 360)] int? TiltAngle = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? TiltPercent = null,
    [property: CanonicalEnum(typeof(CoverDeviceClassTokens))] string? DeviceClass = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Cover, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a door <b>lock</b>. <c>DoorState</c> is the door panel's open/closed state
/// (distinct from the lock bolt); <c>ChangedBy</c> is a free-string, no token vocabulary.</summary>
public sealed record LockDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalEnum(typeof(LockStateTokens))] string LockState,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalEnum(typeof(DoorStateTokens))] string? DoorState = null,
    string? ChangedBy = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Lock, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a <b>fan</b>. <c>Percent</c> is a lossless 0-100% speed that coexists with
/// the named <c>FanMode</c> presets.</summary>
public sealed record FanDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    [property: CanonicalEnum(typeof(FanModeTokens))] string? FanMode = null,
    bool? Oscillating = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalStep(1)] int? Percent = null,
    [property: CanonicalOpenEnum] string? PresetMode = null,
    [property: CanonicalEnum(typeof(FanDirectionTokens))] string? Direction = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Fan, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a combined <b>smoke and/or carbon-monoxide detector</b>, since one source maps
/// to one canonical device: a smoke-only device sets <c>SmokeDetected</c>, a CO-only sets <c>CoDetected</c>, a combined device sets both.</summary>
public sealed record SmokeCoDetectorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool? SmokeDetected = null,
    bool? CoDetected = null,
    [property: CanonicalUnit(CanonicalUnits.PartsPerMillion)] double? CoPpm = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? TestMode = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    bool? EndOfLife = null,
    bool? FaultDetected = null,
    bool? Muted = null,
    [property: CanonicalEnum(typeof(DetectorSensitivityTokens)), CanonicalRole(CapabilityRole.Setting)] string? Sensitivity = null,
    [property: CanonicalEnum(typeof(AlarmStateTokens))] string? AlarmState = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.SmokeCoDetector, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a combustible-/natural-gas (or LPG) leak <b>detector</b>, mirroring
/// <see cref="SmokeCoDetectorDevice"/> with gas semantics — first-class rather than folded into <see cref="SensorDevice"/>.</summary>
public sealed record GasDetectorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool? GasDetected = null,
    [property: CanonicalUnit(CanonicalUnits.PartsPerMillion)] double? GasConcentration = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? TestMode = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    bool? EndOfLife = null,
    bool? FaultDetected = null,
    bool? Muted = null,
    [property: CanonicalEnum(typeof(DetectorSensitivityTokens)), CanonicalRole(CapabilityRole.Setting)] string? Sensitivity = null,
    [property: CanonicalEnum(typeof(AlarmStateTokens))] string? AlarmState = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.GasDetector, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a water / gas / fluid <b>valve</b> (open/close actuator).</summary>
public sealed record ValveDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOpen,
    [property: CanonicalEnum(typeof(ValveStateTokens)), CanonicalCommand] string? State = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? Position = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Valve, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a <b>siren</b> / alarm sounder. <c>Strobe</c> is a flat boolean, not an
/// OpenEnum, since it is a real, common on/off siren feature.</summary>
public sealed record SirenDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    [property: CanonicalOpenEnum, CanonicalRole(CapabilityRole.Setting)] string? Tone = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Setting)] int? Volume = null,
    [property: CanonicalUnit(CanonicalUnits.Second), Range(0, 86400), CanonicalRole(CapabilityRole.Setting)] int? Duration = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    bool? Strobe = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Siren, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a <b>humidifier</b> or dehumidifier (discriminated by <c>DeviceClass</c>).</summary>
public sealed record HumidifierDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] double? CurrentHumidity = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? TargetHumidity = null,
    [property: CanonicalOpenEnum] string? Mode = null,
    [property: CanonicalEnum(typeof(HumidifierDeviceClassTokens))] string? DeviceClass = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Humidifier, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a <b>water heater</b> / boiler. <c>Mode</c> is intentionally an OpenEnum so a
/// driver advertises exactly the modes its device supports, rather than a forced closed set.</summary>
public sealed record WaterHeaterDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? CurrentTemperature = null,
    [property: CanonicalUnit(CanonicalUnits.Celsius)] double? TargetTemperature = null,
    [property: CanonicalOpenEnum] string? Mode = null,
    bool? AwayMode = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.WaterHeater, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a network <b>coordinator</b> / hub / gateway.</summary>
public sealed record CoordinatorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] string? FirmwareVersion = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] string? NetworkChannel = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] string? NetworkAddress = null,
    [property: CanonicalUnit(CanonicalUnits.Count), Range(0, int.MaxValue), CanonicalRole(CapabilityRole.Diagnostic)] int? PairedDeviceCount = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Coordinator, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a <b>robot vacuum</b>. <c>Command</c> is a closed writable verb set
/// (start/pause/stop/return_to_base/locate); an EMPTY <c>SelectedAreas</c> means the whole home, not "none".</summary>
public sealed record VacuumDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalEnum(typeof(VacuumActivityTokens))] string? Activity = null,
    [property: CanonicalEnum(typeof(VacuumCommandTokens)), CanonicalCommand] string? Command = null,
    [property: CanonicalOpenEnum] string? FanSpeed = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100), CanonicalRole(CapabilityRole.Diagnostic)] double? BatteryLevel = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Vacuum, Online, LastUpdateUtc, UnmappedProperties)
{
    /// <summary>The service areas the robot is currently set to clean. EMPTY means the whole home; null means
    /// the device has not reported a selection.</summary>
    [CanonicalTokenSet]
    public IReadOnlyList<string>? SelectedAreas { get; init; }

    /// <summary>The area the robot reports it is working in right now, as the device names it.</summary>
    [CanonicalOpenEnum]
    public string? CurrentArea { get; init; }
}

/// <summary>Canonical model of a <b>media player</b> / streamer — the most capability-rich canonical type;
/// every member is optional since a player declares whatever subset it exposes.</summary>
public sealed record MediaPlayerDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalEnum(typeof(MediaPlayerStateTokens))] string? State = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? Volume = null,
    bool? IsMuted = null,
    [property: CanonicalOpenEnum] string? Source = null,
    [property: CanonicalOpenEnum] string? SoundMode = null,
    string? MediaTitle = null,
    string? MediaArtist = null,
    [property: CanonicalEnum(typeof(MediaPlayerCommandTokens)), CanonicalCommand] string? Command = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    [property: CanonicalUnit(CanonicalUnits.Second)] double? Position = null,
    [property: CanonicalUnit(CanonicalUnits.Second)] double? Duration = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.MediaPlayer, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of an intruder-<b>alarm control panel</b> / keypad. A code/PIN is deliberately NOT
/// modelled here — it is a secret, so code-required panels route it through the raw-properties escape hatch instead.</summary>
public sealed record AlarmControlPanelDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalEnum(typeof(AlarmControlPanelStateTokens))] string State,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? BatteryLow = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.AlarmControlPanel, Online, LastUpdateUtc, UnmappedProperties);

/// <summary>Canonical model of a <b>camera</b>. No URL, token or credential is ever a capability here: this
/// state is pushed over SignalR to everyone with device access, so the playable transport is negotiated by dedicated camera endpoints instead.</summary>
public sealed record CameraDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    [property: CanonicalEnum(typeof(CameraStreamStateTokens)), CanonicalRole(CapabilityRole.Diagnostic)] string? StreamState = null,
    bool? Motion = null,
    bool? MotionDetection = null,
    [property: CanonicalUnit(CanonicalUnits.Index), CanonicalRole(CapabilityRole.Setting)] int? MotionSensitivity = null,
    bool? PrivacyShutter = null,
    bool? LivestreamPrivacy = null,
    bool? RecordingPrivacy = null,
    bool? Recording = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? SnapshotRecording = null,
    [property: CanonicalEnum(typeof(TriStateAutoTokens)), CanonicalRole(CapabilityRole.Setting)] string? NightVision = null,
    [property: CanonicalEnum(typeof(TriStateAutoTokens)), CanonicalRole(CapabilityRole.Setting)] string? NightVisionIllumination = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? HdrMode = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? ImageFlipHorizontal = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? ImageFlipVertical = null,
    [property: CanonicalUnit(CanonicalUnits.Degree), Range(0, 359), CanonicalRole(CapabilityRole.Setting)] int? ImageRotation = null,
    [property: CanonicalUnit(CanonicalUnits.FramesPerSecond), CanonicalRole(CapabilityRole.Diagnostic)] double? FrameRate = null,
    [property: CanonicalUnit(CanonicalUnits.Degree)] double? Pan = null,
    [property: CanonicalUnit(CanonicalUnits.Degree)] double? Tilt = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? Zoom = null,
    [property: CanonicalOpenEnum] string? PtzPreset = null,
    [property: CanonicalRole(CapabilityRole.Diagnostic)] bool? PtzMoving = null,
    bool? MicrophoneMuted = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? MicrophoneVolume = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? MicrophoneAgc = null,
    bool? SpeakerMuted = null,
    [property: CanonicalUnit(CanonicalUnits.Percent), Range(0, 100)] int? SpeakerVolume = null,
    [property: CanonicalEnum(typeof(TwoWayTalkTokens)), CanonicalRole(CapabilityRole.Diagnostic)] string? TwoWayTalk = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? StatusLight = null,
    [property: CanonicalEnum(typeof(ThreeLevelAutoTokens)), CanonicalRole(CapabilityRole.Setting)] string? StatusLightBrightness = null,
    [property: CanonicalRole(CapabilityRole.Setting)] bool? ChimeEnabled = null,
    [property: CanonicalOpenEnum, CanonicalRole(CapabilityRole.Setting)] string? ChimeSound = null,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null)
    : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Camera, Online, LastUpdateUtc, UnmappedProperties);
