using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Fluent builder for a canonical <see cref="ClimateDevice"/> — the richest device type, with ~24
/// optional members where a positional constructor would be unreadable and error-prone. Enum members take canonical tokens (map vendor tokens with <see cref="Values.EnumTokenMap"/> first); temperatures are canonical °C (convert vendor °F with <see cref="Units.UnitConverters.FahrenheitToCelsius(double)"/> first). Result is a real instance, never a dictionary.</summary>
public sealed class ClimateDeviceBuilder : CanonicalDeviceBuilderBase<ClimateDeviceBuilder>
{
    private double? _currentTemperature;
    private double? _targetTemperature;
    private double? _setpointMin;
    private double? _setpointMax;
    private string? _mode;
    private string? _runningState;
    private double? _localTemperatureCalibration;
    private string? _preset;
    private double? _position;
    private bool? _batteryLow;
    private string? _workdaysSchedule;
    private string? _holidaysSchedule;
    private string? _childLock;
    private string? _awayMode;
    private string? _autoLock;
    private string? _windowDetection;
    private double? _ecoTemperature;
    private double? _comfortTemperature;
    private double? _awayPresetTemperature;
    private double? _boostTime;
    private double? _awayPresetDays;
    private string? _week;
    private double? _heatingSetpoint;
    private double? _coolingSetpoint;
    private double? _currentHumidity;
    private double? _targetHumidity;
    private string? _fanMode;
    private string? _swingMode;
    private string? _swingHorizontalMode;

    internal ClimateDeviceBuilder(Guid id, string sourceId, string friendlyName)
        : base(id, sourceId, friendlyName)
    {
    }

    /// <summary>Sets the current temperature in canonical °C (<c>climate.currentTemperature</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithCurrentTemperatureCelsius(double? celsius)
    {
        _currentTemperature = celsius;
        return this;
    }

    /// <summary>Sets the target temperature in canonical °C (<c>climate.targetTemperature</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithTargetTemperatureCelsius(double? celsius)
    {
        _targetTemperature = celsius;
        return this;
    }

    /// <summary>Sets the settable setpoint bounds in canonical °C (<c>climate.setpointMin/Max</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithSetpointRangeCelsius(double? minCelsius, double? maxCelsius)
    {
        _setpointMin = minCelsius;
        _setpointMax = maxCelsius;
        return this;
    }

    /// <summary>Sets the system mode (Enum, canonical token from <see cref="ClimateModeTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithMode(string? mode)
    {
        _mode = mode;
        return this;
    }

    /// <summary>Sets the running state (Enum, canonical token from <see cref="ClimateRunningStateTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithRunningState(string? runningState)
    {
        _runningState = runningState;
        return this;
    }

    /// <summary>Sets the local-temperature calibration offset in canonical °C (<c>climate.localTemperatureCalibration</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithLocalTemperatureCalibrationCelsius(double? celsius)
    {
        _localTemperatureCalibration = celsius;
        return this;
    }

    /// <summary>Sets the preset (Enum, canonical token from <see cref="ClimatePresetTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithPreset(string? preset)
    {
        _preset = preset;
        return this;
    }

    /// <summary>Sets the valve/damper position in canonical percent 0–100 (<c>climate.position</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithPositionPercent(double? percent)
    {
        _position = percent;
        return this;
    }

    /// <summary>Sets the battery-low flag (Toggle, <c>climate.batteryLow</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithBatteryLow(bool? batteryLow)
    {
        _batteryLow = batteryLow;
        return this;
    }

    /// <summary>Sets the opaque workdays-schedule text (Text, <c>climate.workdaysSchedule</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithWorkdaysSchedule(string? schedule)
    {
        _workdaysSchedule = schedule;
        return this;
    }

    /// <summary>Sets the opaque holidays-schedule text (Text, <c>climate.holidaysSchedule</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithHolidaysSchedule(string? schedule)
    {
        _holidaysSchedule = schedule;
        return this;
    }

    /// <summary>Sets the child-lock state (Enum, canonical token from <see cref="ChildLockTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithChildLock(string? childLock)
    {
        _childLock = childLock;
        return this;
    }

    /// <summary>Sets the away-mode switch (Enum, canonical token from <see cref="EnabledDisabledTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithAwayMode(string? awayMode)
    {
        _awayMode = awayMode;
        return this;
    }

    /// <summary>Sets the auto-lock switch (Enum, canonical token from <see cref="EnabledDisabledTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithAutoLock(string? autoLock)
    {
        _autoLock = autoLock;
        return this;
    }

    /// <summary>Sets the window-detection switch (Enum, canonical token from <see cref="EnabledDisabledTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithWindowDetection(string? windowDetection)
    {
        _windowDetection = windowDetection;
        return this;
    }

    /// <summary>Sets the eco-preset temperature in canonical °C (<c>climate.ecoTemperature</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithEcoTemperatureCelsius(double? celsius)
    {
        _ecoTemperature = celsius;
        return this;
    }

    /// <summary>Sets the comfort-preset temperature in canonical °C (<c>climate.comfortTemperature</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithComfortTemperatureCelsius(double? celsius)
    {
        _comfortTemperature = celsius;
        return this;
    }

    /// <summary>Sets the away-preset temperature in canonical °C (<c>climate.awayPresetTemperature</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithAwayPresetTemperatureCelsius(double? celsius)
    {
        _awayPresetTemperature = celsius;
        return this;
    }

    /// <summary>Sets the boost duration in canonical minutes (<c>climate.boostTime</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithBoostTimeMinutes(double? minutes)
    {
        _boostTime = minutes;
        return this;
    }

    /// <summary>Sets the away-preset length in canonical days (<c>climate.awayPresetDays</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithAwayPresetDays(double? days)
    {
        _awayPresetDays = days;
        return this;
    }

    /// <summary>Sets the weekly-schedule grouping (Enum, canonical token from <see cref="ScheduleWeekTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithWeek(string? week)
    {
        _week = week;
        return this;
    }

    /// <summary>Sets the dual (cool-capable) heating setpoint in canonical °C (<c>climate.heatingSetpoint</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithHeatingSetpointCelsius(double? celsius)
    {
        _heatingSetpoint = celsius;
        return this;
    }

    /// <summary>Sets the dual (cool-capable) cooling setpoint in canonical °C (<c>climate.coolingSetpoint</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithCoolingSetpointCelsius(double? celsius)
    {
        _coolingSetpoint = celsius;
        return this;
    }

    /// <summary>Sets the measured relative humidity in canonical percent 0–100 (<c>climate.currentHumidity</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithCurrentHumidityPercent(double? percent)
    {
        _currentHumidity = percent;
        return this;
    }

    /// <summary>Sets the target humidity setpoint in canonical percent 0–100 (<c>climate.targetHumidity</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithTargetHumidityPercent(double? percent)
    {
        _targetHumidity = percent;
        return this;
    }

    /// <summary>Sets the HVAC fan-speed mode (Enum, canonical token from <see cref="ClimateFanModeTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithFanMode(string? fanMode)
    {
        _fanMode = fanMode;
        return this;
    }

    /// <summary>Sets the vertical swing mode (Enum, canonical token from <see cref="ClimateSwingModeTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithSwingMode(string? swingMode)
    {
        _swingMode = swingMode;
        return this;
    }

    /// <summary>Sets the horizontal swing mode (Enum, canonical token from <see cref="ClimateSwingModeTokens"/>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public ClimateDeviceBuilder WithSwingHorizontalMode(string? swingHorizontalMode)
    {
        _swingHorizontalMode = swingHorizontalMode;
        return this;
    }

    /// <summary>Builds the canonical <see cref="ClimateDevice"/>.</summary>
    /// <returns>A real <see cref="ClimateDevice"/> instance carrying the configured canonical values.</returns>
    public ClimateDevice Build() =>
        new(Id, SourceId, FriendlyName, OnlineValue, LastUpdateUtcValue,
            _currentTemperature, _targetTemperature, _setpointMin, _setpointMax,
            _mode, _runningState, _localTemperatureCalibration, _preset, _position, _batteryLow,
            _workdaysSchedule, _holidaysSchedule, _childLock, _awayMode, _autoLock, _windowDetection,
            _ecoTemperature, _comfortTemperature, _awayPresetTemperature, _boostTime, _awayPresetDays, _week,
            UnmappedOrNull,
            _heatingSetpoint, _coolingSetpoint,
            _currentHumidity, _targetHumidity,
            _fanMode, _swingMode, _swingHorizontalMode);
}
