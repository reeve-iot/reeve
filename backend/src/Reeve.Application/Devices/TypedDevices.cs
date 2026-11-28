namespace Reeve.Application.Devices;

public abstract record TypedDevice(
    Guid Id,
    string SourceId,
    string FriendlyName,
    DeviceType Type,
    bool Online,
    DateTimeOffset? LastUpdateUtc,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null);

public sealed record SwitchDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    IReadOnlyCollection<SwitchChannel> Channels,
    SwitchBacklight? Backlight = null,
    PowerOnBehavior? PowerOnBehavior = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Switch, Online, LastUpdateUtc, UnmappedProperties);

public sealed record LightDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    int? Brightness = null,
    int? ColorTemperature = null,
    LightColor? Color = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Light, Online, LastUpdateUtc, UnmappedProperties);

public sealed record OutletDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    IReadOnlyCollection<OutletChannel> Channels,
    PowerMetrics? PowerMetrics = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Outlet, Online, LastUpdateUtc, UnmappedProperties);

public sealed record SensorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    double? Temperature = null,
    double? Humidity = null,
    double? Illuminance = null,
    double? Pressure = null,
    bool? MotionDetected = null,
    bool? BatteryLow = null,
    double? BatteryLevel = null,
    int? LinkQuality = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Sensor, Online, LastUpdateUtc, UnmappedProperties);

public sealed record ClimateDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    double? CurrentTemperature = null,
    double? TargetTemperature = null,
    double? SetpointMin = null,
    double? SetpointMax = null,
    string? Mode = null,
    IReadOnlyCollection<string>? AvailableModes = null,
    string? RunningState = null,
    IReadOnlyCollection<string>? AvailableRunningStates = null,
    double? LocalTemperatureCalibration = null,
    string? Preset = null,
    IReadOnlyCollection<string>? AvailablePresets = null,
    double? Position = null,
    bool? BatteryLow = null,
    string? WorkdaysSchedule = null,
    string? HolidaysSchedule = null,
    string? ChildLock = null,
    IReadOnlyCollection<string>? AvailableChildLocks = null,
    string? AwayMode = null,
    string? AutoLock = null,
    string? WindowDetection = null,
    double? EcoTemperature = null,
    double? ComfortTemperature = null,
    double? AwayPresetTemperature = null,
    double? BoostTime = null,
    double? AwayPresetDays = null,
    string? Week = null,
    IReadOnlyCollection<string>? AvailableWeeks = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Climate, Online, LastUpdateUtc, UnmappedProperties);

public sealed record CoverDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    int Position,
    string? State = null,
    bool? Moving = null,
    int? TiltAngle = null,
    bool? BatteryLow = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Cover, Online, LastUpdateUtc, UnmappedProperties);

public sealed record LockDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    string LockState,
    double? BatteryLevel = null,
    bool? BatteryLow = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Lock, Online, LastUpdateUtc, UnmappedProperties);

public sealed record FanDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool IsOn,
    string? FanMode = null,
    IReadOnlyCollection<string>? AvailableFanModes = null,
    bool? Oscillating = null,
    bool? BatteryLow = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Fan, Online, LastUpdateUtc, UnmappedProperties);

public sealed record SmokeCoDetectorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    bool? SmokeDetected = null,
    bool? CoDetected = null,
    double? CoPpm = null,
    bool? TestMode = null,
    double? BatteryLevel = null,
    bool? BatteryLow = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.SmokeCoDetector, Online, LastUpdateUtc, UnmappedProperties);

public sealed record CoordinatorDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    string? FirmwareVersion = null,
    string? NetworkAddress = null,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Coordinator, Online, LastUpdateUtc, UnmappedProperties);

public sealed record UnknownDevice(
    Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc,
    IReadOnlyCollection<UnmappedProperty>? UnmappedProperties = null)
    : TypedDevice(Id, SourceId, FriendlyName, DeviceType.Unknown, Online, LastUpdateUtc, UnmappedProperties);
