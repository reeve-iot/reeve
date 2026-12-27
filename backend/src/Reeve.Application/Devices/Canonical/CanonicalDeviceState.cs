using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.Canonical;

public sealed class CanonicalDeviceState
{
    private readonly Dictionary<string, IReadOnlySet<int>> declaredChannelNumbers;
    private readonly Dictionary<string, CapabilityAvailability> declaredChannelLists;

    internal CanonicalDeviceState(
        CanonicalContracts.CanonicalDevice device,
        CapabilityAvailabilityDescriptor? descriptor = null)
    {
        Device = device;
        declaredChannelNumbers = descriptor?.Capabilities
                .Where(capability => capability.Kind == CapabilityKind.Channel)
                .GroupBy(capability => capability.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key,
                group => DeclaredChannelNumbersHelper.GetDeclaredNumbers(group.First()) ?? (IReadOnlySet<int>)new HashSet<int>(),
                StringComparer.Ordinal)
            ?? new Dictionary<string, IReadOnlySet<int>>(StringComparer.Ordinal);
        declaredChannelLists = descriptor?.Capabilities
                .Where(capability => capability.Kind == CapabilityKind.Channel)
                .GroupBy(capability => capability.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)
            ?? new Dictionary<string, CapabilityAvailability>(StringComparer.Ordinal);
    }

    public CanonicalContracts.CanonicalDevice Device { get; }

    public bool IsChannelDeclared(string capabilityKey) =>
        ChannelMemberKeys.TryParse(capabilityKey, out var root, out var number, out var member)
        && declaredChannelLists.TryGetValue(ChannelMemberKeys.ListKey(root), out var list)
        && ChannelMemberDeclarations.IsDeclared(list, number, member);

    public CanonicalDeviceState WithDescriptor(CapabilityAvailabilityDescriptor? descriptor) =>
        new(Device, descriptor);

    public CapabilityKind? GetKind(string capabilityKey)
    {
        if (string.IsNullOrWhiteSpace(capabilityKey))
        {
            return null;
        }

        if (CanonicalPropertyKey.TryParseMember(capabilityKey, out _, out _, out var channelMember))
        {
            return channelMember.Kind;
        }

        if (CanonicalPropertyKey.TryParse(capabilityKey, out _, out _, out _))
        {
            return CapabilityKind.Toggle;
        }

        if (!CanonicalCapabilityCatalog.All.TryGetValue(Device.Type, out var descriptors))
        {
            return null;
        }

        foreach (var descriptor in descriptors)
        {
            if (string.Equals(descriptor.Key, capabilityKey, StringComparison.Ordinal))
            {
                return descriptor.Kind;
            }
        }

        return null;
    }

    public bool TryGetValue(string capabilityKey, out CanonicalCapabilityValue value)
    {
        if (TryResolve(capabilityKey, out var kind, out var boolean, out var number, out var text))
        {
            switch (kind)
            {
                case CapabilityKind.Toggle:
                    value = CanonicalCapabilityValue.Toggle(boolean);
                    return true;
                case CapabilityKind.Number:
                    value = CanonicalCapabilityValue.OfNumber(number);
                    return true;
                case CapabilityKind.Enum:
                    value = CanonicalCapabilityValue.Enum(text!);
                    return true;
                case CapabilityKind.Text:
                    value = CanonicalCapabilityValue.OfText(text!);
                    return true;
                case CapabilityKind.OpenEnum:
                    value = CanonicalCapabilityValue.OfOpenEnum(text!);
                    return true;
            }
        }

        value = default;
        return false;
    }

    public bool TryGetToggle(string capabilityKey, out bool value)
    {
        if (TryResolve(capabilityKey, out var kind, out var boolean, out _, out _) && kind == CapabilityKind.Toggle)
        {
            value = boolean;
            return true;
        }

        value = false;
        return false;
    }

    public bool TryGetNumber(string capabilityKey, out double value)
    {
        if (TryResolve(capabilityKey, out var kind, out _, out var number, out _) && kind == CapabilityKind.Number)
        {
            value = number;
            return true;
        }

        value = 0d;
        return false;
    }

    public bool TryGetEnum(string capabilityKey, [NotNullWhen(true)] out string? token)
    {
        if (TryResolve(capabilityKey, out var kind, out _, out _, out var text) && kind == CapabilityKind.Enum && text is not null)
        {
            token = text;
            return true;
        }

        token = null;
        return false;
    }

    public bool TryGetText(string capabilityKey, [NotNullWhen(true)] out string? text)
    {
        if (TryResolve(capabilityKey, out var kind, out _, out _, out var value) && kind == CapabilityKind.Text && value is not null)
        {
            text = value;
            return true;
        }

        text = null;
        return false;
    }

    public bool TryGetOpenEnum(string capabilityKey, [NotNullWhen(true)] out string? text)
    {
        if (TryResolve(capabilityKey, out var kind, out _, out _, out var value) && kind == CapabilityKind.OpenEnum && value is not null)
        {
            text = value;
            return true;
        }

        text = null;
        return false;
    }

    private static readonly HashSet<string> WriteOnlyKeys = new(StringComparer.Ordinal) { "chime.command", "appliance.command", "airpurifier.command" };

    public static bool IsWriteOnly(string capabilityKey) => WriteOnlyKeys.Contains(capabilityKey);

    private bool TryResolve(string capabilityKey, out CapabilityKind kind, out bool boolean, out double number, out string? text)
    {
        kind = default;
        boolean = false;
        number = 0d;
        text = null;

        if (string.IsNullOrWhiteSpace(capabilityKey))
        {
            return false;
        }

        if (ChannelMemberKeys.TryParse(capabilityKey, out var channelRoot, out var channelIndex, out var channelMember))
        {
            return TryResolveChannel(channelRoot, channelIndex, channelMember, ref kind, ref boolean, ref number, ref text);
        }

        return Device switch
        {
            CanonicalContracts.SwitchDevice d => TryResolveSwitch(d, capabilityKey, ref kind, ref boolean, ref text),
            CanonicalContracts.LightDevice d => TryResolveLight(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.OutletDevice d => TryResolveOutlet(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.SensorDevice d => TryResolveSensor(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.ClimateDevice d => TryResolveClimate(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.CoverDevice d => TryResolveCover(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.LockDevice d => TryResolveLock(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.FanDevice d => TryResolveFan(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.SmokeCoDetectorDevice d => TryResolveSmokeCo(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.GasDetectorDevice d => TryResolveGasDetector(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.ValveDevice d => TryResolveValve(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.SirenDevice d => TryResolveSiren(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.CoordinatorDevice d => TryResolveCoordinator(d, capabilityKey, ref kind, ref number, ref text),
            CanonicalContracts.HumidifierDevice d => TryResolveHumidifier(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.WaterHeaterDevice d => TryResolveWaterHeater(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.VacuumDevice d => TryResolveVacuum(d, capabilityKey, ref kind, ref number, ref text),
            CanonicalContracts.MediaPlayerDevice d => TryResolveMediaPlayer(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.AlarmControlPanelDevice d => TryResolveAlarmControlPanel(d, capabilityKey, ref kind, ref boolean, ref text),
            CanonicalContracts.CameraDevice d => TryResolveCamera(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.ChimeDevice d => TryResolveChime(d, capabilityKey, ref kind, ref boolean, ref text),
            CanonicalContracts.ApplianceDevice d => TryResolveAppliance(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.AirPurifierDevice d => TryResolveAirPurifier(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.EvChargerDevice d => TryResolveEvCharger(d, capabilityKey, ref kind, ref boolean, ref number, ref text),
            CanonicalContracts.SceneControllerDevice d => TryResolveSceneController(d, capabilityKey, ref kind, ref boolean, ref number),
            _ => false,
        };
    }

    private static bool Toggle(bool value, ref CapabilityKind kind, ref bool boolean)
    {
        kind = CapabilityKind.Toggle;
        boolean = value;
        return true;
    }

    private static bool Number(double? value, ref CapabilityKind kind, ref double number)
    {
        if (value is null)
        {
            return false;
        }

        kind = CapabilityKind.Number;
        number = value.Value;
        return true;
    }

    private static bool Enum(string? token, ref CapabilityKind kind, ref string? text)
    {
        if (token is null)
        {
            return false;
        }

        kind = CapabilityKind.Enum;
        text = token;
        return true;
    }

    private static bool Text(string? value, ref CapabilityKind kind, ref string? text)
    {
        if (value is null)
        {
            return false;
        }

        kind = CapabilityKind.Text;
        text = value;
        return true;
    }

    private static bool OpenEnum(string? value, ref CapabilityKind kind, ref string? text)
    {
        if (value is null)
        {
            return false;
        }

        kind = CapabilityKind.OpenEnum;
        text = value;
        return true;
    }

    private static bool TryResolveSwitch(CanonicalContracts.SwitchDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref string? text) => key switch
    {
        "switch.backlight" => d.Backlight is { } b && Toggle(b, ref kind, ref boolean),
        "switch.powerOnBehavior" => Enum(d.PowerOnBehavior, ref kind, ref text),
        "switch.childLock" => Enum(d.ChildLock, ref kind, ref text),
        "switch.indicatorMode" => OpenEnum(d.IndicatorMode, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveLight(CanonicalContracts.LightDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "light.isOn" => Toggle(d.IsOn, ref kind, ref boolean),
        "light.brightness" => Number(d.Brightness, ref kind, ref number),
        "light.colorTemperature" => Number(d.ColorTemperature, ref kind, ref number),
        "light.effect" => OpenEnum(d.Effect, ref kind, ref text),
        "light.transition" => Number(d.Transition, ref kind, ref number),
        "light.colorMode" => OpenEnum(d.ColorMode, ref kind, ref text),
        "light.effectSpeed" => Number(d.EffectSpeed, ref kind, ref number),
        "light.musicMode" => d.MusicMode is { } music && Toggle(music, ref kind, ref boolean),
        "light.musicEffect" => OpenEnum(d.MusicEffect, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveOutlet(CanonicalContracts.OutletDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "outlet.power.power" => Number(d.Power?.Power, ref kind, ref number),
        "outlet.power.energy" => Number(d.Power?.Energy, ref kind, ref number),
        "outlet.power.voltage" => Number(d.Power?.Voltage, ref kind, ref number),
        "outlet.power.current" => Number(d.Power?.Current, ref kind, ref number),
        "outlet.backlight" => d.Backlight is { } b && Toggle(b, ref kind, ref boolean),
        "outlet.powerOnBehavior" => Enum(d.PowerOnBehavior, ref kind, ref text),
        "outlet.childLock" => Enum(d.ChildLock, ref kind, ref text),
        "outlet.indicatorMode" => OpenEnum(d.IndicatorMode, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveSensor(CanonicalContracts.SensorDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "sensor.temperature" => Number(d.Temperature, ref kind, ref number),
        "sensor.humidity" => Number(d.Humidity, ref kind, ref number),
        "sensor.illuminance" => Number(d.Illuminance, ref kind, ref number),
        "sensor.pressure" => Number(d.Pressure, ref kind, ref number),
        "sensor.motionDetected" => d.MotionDetected is { } m && Toggle(m, ref kind, ref boolean),
        "sensor.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "sensor.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "sensor.linkQuality" => Number(d.LinkQuality, ref kind, ref number),
        "sensor.contactOpen" => d.ContactOpen is { } c && Toggle(c, ref kind, ref boolean),
        "sensor.co2" => Number(d.Co2, ref kind, ref number),
        "sensor.voc" => Number(d.Voc, ref kind, ref number),
        "sensor.pm1" => Number(d.Pm1, ref kind, ref number),
        "sensor.pm25" => Number(d.Pm25, ref kind, ref number),
        "sensor.pm10" => Number(d.Pm10, ref kind, ref number),
        "sensor.formaldehyde" => Number(d.Formaldehyde, ref kind, ref number),
        "sensor.airQualityIndex" => Number(d.AirQualityIndex, ref kind, ref number),
        "sensor.soilMoisture" => Number(d.SoilMoisture, ref kind, ref number),
        "sensor.noise" => Number(d.Noise, ref kind, ref number),
        "sensor.uvIndex" => Number(d.UvIndex, ref kind, ref number),
        "sensor.power" => Number(d.Power, ref kind, ref number),
        "sensor.energy" => Number(d.Energy, ref kind, ref number),
        "sensor.voltage" => Number(d.Voltage, ref kind, ref number),
        "sensor.current" => Number(d.Current, ref kind, ref number),
        "sensor.occupancyDetected" => d.OccupancyDetected is { } oc && Toggle(oc, ref kind, ref boolean),
        "sensor.presenceDetected" => d.PresenceDetected is { } pr && Toggle(pr, ref kind, ref boolean),
        "sensor.leakDetected" => d.LeakDetected is { } lk && Toggle(lk, ref kind, ref boolean),
        "sensor.rainDetected" => d.RainDetected is { } rn && Toggle(rn, ref kind, ref boolean),
        "sensor.freezeDetected" => d.FreezeDetected is { } fz && Toggle(fz, ref kind, ref boolean),
        "sensor.vibrationDetected" => d.VibrationDetected is { } vb && Toggle(vb, ref kind, ref boolean),
        "sensor.tamperDetected" => d.TamperDetected is { } tp && Toggle(tp, ref kind, ref boolean),
        "sensor.gasDetected" => d.GasDetected is { } gs && Toggle(gs, ref kind, ref boolean),
        "sensor.flow" => Number(d.Flow, ref kind, ref number),
        "sensor.carbonMonoxide" => Number(d.CarbonMonoxide, ref kind, ref number),
        "sensor.nitrogenDioxide" => Number(d.NitrogenDioxide, ref kind, ref number),
        "sensor.ozone" => Number(d.Ozone, ref kind, ref number),
        "sensor.radon" => Number(d.Radon, ref kind, ref number),
        "sensor.energyPrice" => Number(d.EnergyPrice, ref kind, ref number),
        "sensor.energyPriceCurrency" => Text(d.EnergyPriceCurrency, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveClimate(CanonicalContracts.ClimateDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "climate.currentTemperature" => Number(d.CurrentTemperature, ref kind, ref number),
        "climate.targetTemperature" => Number(d.TargetTemperature, ref kind, ref number),
        "climate.setpointMin" => Number(d.SetpointMin, ref kind, ref number),
        "climate.setpointMax" => Number(d.SetpointMax, ref kind, ref number),
        "climate.mode" => Enum(d.Mode, ref kind, ref text),
        "climate.runningState" => Enum(d.RunningState, ref kind, ref text),
        "climate.localTemperatureCalibration" => Number(d.LocalTemperatureCalibration, ref kind, ref number),
        "climate.preset" => Enum(d.Preset, ref kind, ref text),
        "climate.position" => Number(d.Position, ref kind, ref number),
        "climate.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "climate.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "climate.workdaysSchedule" => Text(d.WorkdaysSchedule, ref kind, ref text),
        "climate.holidaysSchedule" => Text(d.HolidaysSchedule, ref kind, ref text),
        "climate.childLock" => Enum(d.ChildLock, ref kind, ref text),
        "climate.awayMode" => Enum(d.AwayMode, ref kind, ref text),
        "climate.autoLock" => Enum(d.AutoLock, ref kind, ref text),
        "climate.windowDetection" => Enum(d.WindowDetection, ref kind, ref text),
        "climate.ecoTemperature" => Number(d.EcoTemperature, ref kind, ref number),
        "climate.comfortTemperature" => Number(d.ComfortTemperature, ref kind, ref number),
        "climate.awayPresetTemperature" => Number(d.AwayPresetTemperature, ref kind, ref number),
        "climate.boostTime" => Number(d.BoostTime, ref kind, ref number),
        "climate.awayPresetDays" => Number(d.AwayPresetDays, ref kind, ref number),
        "climate.week" => Enum(d.Week, ref kind, ref text),
        "climate.heatingSetpoint" => Number(d.HeatingSetpoint, ref kind, ref number),
        "climate.coolingSetpoint" => Number(d.CoolingSetpoint, ref kind, ref number),
        "climate.currentHumidity" => Number(d.CurrentHumidity, ref kind, ref number),
        "climate.targetHumidity" => Number(d.TargetHumidity, ref kind, ref number),
        "climate.fanMode" => Enum(d.FanMode, ref kind, ref text),
        "climate.swingMode" => Enum(d.SwingMode, ref kind, ref text),
        "climate.swingHorizontalMode" => Enum(d.SwingHorizontalMode, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveCover(CanonicalContracts.CoverDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "cover.position" => Number(d.Position, ref kind, ref number),
        "cover.state" => Enum(d.State, ref kind, ref text),
        "cover.moving" => d.Moving is { } m && Toggle(m, ref kind, ref boolean),
        "cover.tiltAngle" => Number(d.TiltAngle, ref kind, ref number),
        "cover.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "cover.tiltPercent" => Number(d.TiltPercent, ref kind, ref number),
        "cover.deviceClass" => Enum(d.DeviceClass, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveLock(CanonicalContracts.LockDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "lock.lockState" => Enum(d.LockState, ref kind, ref text),
        "lock.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "lock.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "lock.doorState" => Enum(d.DoorState, ref kind, ref text),
        "lock.changedBy" => Text(d.ChangedBy, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveFan(CanonicalContracts.FanDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "fan.isOn" => Toggle(d.IsOn, ref kind, ref boolean),
        "fan.fanMode" => Enum(d.FanMode, ref kind, ref text),
        "fan.percent" => Number(d.Percent, ref kind, ref number),
        "fan.oscillating" => d.Oscillating is { } o && Toggle(o, ref kind, ref boolean),
        "fan.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "fan.presetMode" => OpenEnum(d.PresetMode, ref kind, ref text),
        "fan.direction" => Enum(d.Direction, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveSmokeCo(CanonicalContracts.SmokeCoDetectorDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "smokecodetector.smokeDetected" => d.SmokeDetected is { } s && Toggle(s, ref kind, ref boolean),
        "smokecodetector.coDetected" => d.CoDetected is { } co && Toggle(co, ref kind, ref boolean),
        "smokecodetector.coPpm" => Number(d.CoPpm, ref kind, ref number),
        "smokecodetector.testMode" => d.TestMode is { } t && Toggle(t, ref kind, ref boolean),
        "smokecodetector.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "smokecodetector.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "smokecodetector.endOfLife" => d.EndOfLife is { } eol && Toggle(eol, ref kind, ref boolean),
        "smokecodetector.faultDetected" => d.FaultDetected is { } fd && Toggle(fd, ref kind, ref boolean),
        "smokecodetector.muted" => d.Muted is { } mu && Toggle(mu, ref kind, ref boolean),
        "smokecodetector.sensitivity" => Enum(d.Sensitivity, ref kind, ref text),
        "smokecodetector.alarmState" => Enum(d.AlarmState, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveGasDetector(CanonicalContracts.GasDetectorDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "gasdetector.gasDetected" => d.GasDetected is { } g && Toggle(g, ref kind, ref boolean),
        "gasdetector.gasConcentration" => Number(d.GasConcentration, ref kind, ref number),
        "gasdetector.testMode" => d.TestMode is { } t && Toggle(t, ref kind, ref boolean),
        "gasdetector.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "gasdetector.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "gasdetector.endOfLife" => d.EndOfLife is { } eol && Toggle(eol, ref kind, ref boolean),
        "gasdetector.faultDetected" => d.FaultDetected is { } fd && Toggle(fd, ref kind, ref boolean),
        "gasdetector.muted" => d.Muted is { } mu && Toggle(mu, ref kind, ref boolean),
        "gasdetector.sensitivity" => Enum(d.Sensitivity, ref kind, ref text),
        "gasdetector.alarmState" => Enum(d.AlarmState, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveValve(CanonicalContracts.ValveDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "valve.isOpen" => Toggle(d.IsOpen, ref kind, ref boolean),
        "valve.state" => Enum(d.State, ref kind, ref text),
        "valve.position" => Number(d.Position, ref kind, ref number),
        "valve.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        _ => false,
    };

    private static bool TryResolveCoordinator(CanonicalContracts.CoordinatorDevice d, string key, ref CapabilityKind kind, ref double number, ref string? text) => key switch
    {
        "coordinator.firmwareVersion" => Text(d.FirmwareVersion, ref kind, ref text),
        "coordinator.networkChannel" => Text(d.NetworkChannel, ref kind, ref text),
        "coordinator.networkAddress" => Text(d.NetworkAddress, ref kind, ref text),
        "coordinator.pairedDeviceCount" => Number(d.PairedDeviceCount, ref kind, ref number),
        _ => false,
    };

    private static bool TryResolveSiren(CanonicalContracts.SirenDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "siren.isOn" => Toggle(d.IsOn, ref kind, ref boolean),
        "siren.tone" => OpenEnum(d.Tone, ref kind, ref text),
        "siren.volume" => Number(d.Volume, ref kind, ref number),
        "siren.duration" => Number(d.Duration, ref kind, ref number),
        "siren.strobe" => d.Strobe is { } strobe && Toggle(strobe, ref kind, ref boolean),
        _ => false,
    };

    private static bool TryResolveChime(CanonicalContracts.ChimeDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref string? text) => key switch
    {
        "chime.sound" => OpenEnum(d.Sound, ref kind, ref text),
        "chime.enabled" => d.Enabled is { } enabled && Toggle(enabled, ref kind, ref boolean),
        _ => false,
    };

    private static bool TryResolveAppliance(CanonicalContracts.ApplianceDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "appliance.deviceClass" => Enum(d.DeviceClass, ref kind, ref text),
        "appliance.operationalState" => Enum(d.OperationalState, ref kind, ref text),
        "appliance.mode" => OpenEnum(d.Mode, ref kind, ref text),
        "appliance.phase" => Text(d.Phase, ref kind, ref text),
        "appliance.remainingTime" => Number(d.RemainingTime, ref kind, ref number),
        "appliance.error" => Text(d.Error, ref kind, ref text),
        "appliance.isOn" => d.IsOn is { } on && Toggle(on, ref kind, ref boolean),
        _ => false,
    };

    private static bool TryResolveAirPurifier(CanonicalContracts.AirPurifierDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "airpurifier.isOn" => Toggle(d.IsOn, ref kind, ref boolean),
        "airpurifier.fanMode" => Enum(d.FanMode, ref kind, ref text),
        "airpurifier.oscillating" => d.Oscillating is { } o && Toggle(o, ref kind, ref boolean),
        "airpurifier.percent" => Number(d.Percent, ref kind, ref number),
        "airpurifier.presetMode" => OpenEnum(d.PresetMode, ref kind, ref text),
        "airpurifier.direction" => Enum(d.Direction, ref kind, ref text),
        "airpurifier.temperature" => Number(d.Temperature, ref kind, ref number),
        "airpurifier.humidity" => Number(d.Humidity, ref kind, ref number),
        "airpurifier.co2" => Number(d.Co2, ref kind, ref number),
        "airpurifier.voc" => Number(d.Voc, ref kind, ref number),
        "airpurifier.pm1" => Number(d.Pm1, ref kind, ref number),
        "airpurifier.pm25" => Number(d.Pm25, ref kind, ref number),
        "airpurifier.pm10" => Number(d.Pm10, ref kind, ref number),
        "airpurifier.formaldehyde" => Number(d.Formaldehyde, ref kind, ref number),
        "airpurifier.airQualityIndex" => Number(d.AirQualityIndex, ref kind, ref number),
        "airpurifier.airQuality" => Enum(d.AirQuality, ref kind, ref text),
        "airpurifier.hepaFilterLife" => Number(d.HepaFilterLife, ref kind, ref number),
        "airpurifier.carbonFilterLife" => Number(d.CarbonFilterLife, ref kind, ref number),
        "airpurifier.hepaFilterChange" => Enum(d.HepaFilterChange, ref kind, ref text),
        "airpurifier.carbonFilterChange" => Enum(d.CarbonFilterChange, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveEvCharger(CanonicalContracts.EvChargerDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "evcharger.state" => Enum(d.State, ref kind, ref text),
        "evcharger.chargingEnabled" => d.ChargingEnabled is { } enabled && Toggle(enabled, ref kind, ref boolean),
        "evcharger.maximumChargeCurrent" => Number(d.MaximumChargeCurrent, ref kind, ref number),
        "evcharger.circuitCapacity" => Number(d.CircuitCapacity, ref kind, ref number),
        "evcharger.sessionEnergy" => Number(d.SessionEnergy, ref kind, ref number),
        "evcharger.sessionDuration" => Number(d.SessionDuration, ref kind, ref number),
        "evcharger.power" => Number(d.Power, ref kind, ref number),
        "evcharger.energy" => Number(d.Energy, ref kind, ref number),
        "evcharger.mode" => OpenEnum(d.Mode, ref kind, ref text),
        "evcharger.fault" => Text(d.Fault, ref kind, ref text),
        "evcharger.stateOfCharge" => Number(d.StateOfCharge, ref kind, ref number),
        _ => false,
    };

    private static bool TryResolveHumidifier(CanonicalContracts.HumidifierDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "humidifier.isOn" => Toggle(d.IsOn, ref kind, ref boolean),
        "humidifier.currentHumidity" => Number(d.CurrentHumidity, ref kind, ref number),
        "humidifier.targetHumidity" => Number(d.TargetHumidity, ref kind, ref number),
        "humidifier.mode" => OpenEnum(d.Mode, ref kind, ref text),
        "humidifier.deviceClass" => Enum(d.DeviceClass, ref kind, ref text),
        "humidifier.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        _ => false,
    };

    private static bool TryResolveWaterHeater(CanonicalContracts.WaterHeaterDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "waterheater.isOn" => Toggle(d.IsOn, ref kind, ref boolean),
        "waterheater.currentTemperature" => Number(d.CurrentTemperature, ref kind, ref number),
        "waterheater.targetTemperature" => Number(d.TargetTemperature, ref kind, ref number),
        "waterheater.mode" => OpenEnum(d.Mode, ref kind, ref text),
        "waterheater.awayMode" => d.AwayMode is { } am && Toggle(am, ref kind, ref boolean),
        "waterheater.boost" => d.Boost is { } boost && Toggle(boost, ref kind, ref boolean),
        "waterheater.boostDuration" => Number(d.BoostDuration, ref kind, ref number),
        _ => false,
    };

    private static bool TryResolveVacuum(CanonicalContracts.VacuumDevice d, string key, ref CapabilityKind kind, ref double number, ref string? text) => key switch
    {
        "vacuum.activity" => Enum(d.Activity, ref kind, ref text),
        "vacuum.command" => Enum(d.Command, ref kind, ref text),
        "vacuum.fanSpeed" => OpenEnum(d.FanSpeed, ref kind, ref text),
        "vacuum.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "vacuum.currentArea" => OpenEnum(d.CurrentArea, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveMediaPlayer(CanonicalContracts.MediaPlayerDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "mediaplayer.isOn" => d.IsOn is { } on && Toggle(on, ref kind, ref boolean),
        "mediaplayer.state" => Enum(d.State, ref kind, ref text),
        "mediaplayer.volume" => Number(d.Volume, ref kind, ref number),
        "mediaplayer.position" => Number(d.Position, ref kind, ref number),
        "mediaplayer.duration" => Number(d.Duration, ref kind, ref number),
        "mediaplayer.isMuted" => d.IsMuted is { } m && Toggle(m, ref kind, ref boolean),
        "mediaplayer.source" => OpenEnum(d.Source, ref kind, ref text),
        "mediaplayer.soundMode" => OpenEnum(d.SoundMode, ref kind, ref text),
        "mediaplayer.mediaTitle" => Text(d.MediaTitle, ref kind, ref text),
        "mediaplayer.mediaArtist" => Text(d.MediaArtist, ref kind, ref text),
        "mediaplayer.command" => Enum(d.Command, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveAlarmControlPanel(CanonicalContracts.AlarmControlPanelDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref string? text) => key switch
    {
        "alarmcontrolpanel.state" => Enum(d.State, ref kind, ref text),
        "alarmcontrolpanel.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        _ => false,
    };

    private static bool TryResolveCamera(CanonicalContracts.CameraDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) =>
        TryResolveCameraMotion(d, key, ref kind, ref boolean, ref number, ref text)
        || TryResolveCameraImage(d, key, ref kind, ref boolean, ref number, ref text)
        || TryResolveCameraAudio(d, key, ref kind, ref boolean, ref number, ref text);

    private static bool TryResolveCameraMotion(CanonicalContracts.CameraDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "camera.streamState" => Enum(d.StreamState, ref kind, ref text),
        "camera.motion" => d.Motion is { } m && Toggle(m, ref kind, ref boolean),
        "camera.motionDetection" => d.MotionDetection is { } md && Toggle(md, ref kind, ref boolean),
        "camera.motionSensitivity" => Number(d.MotionSensitivity, ref kind, ref number),
        "camera.privacyShutter" => d.PrivacyShutter is { } ps && Toggle(ps, ref kind, ref boolean),
        "camera.livestreamPrivacy" => d.LivestreamPrivacy is { } lp && Toggle(lp, ref kind, ref boolean),
        "camera.recordingPrivacy" => d.RecordingPrivacy is { } rp && Toggle(rp, ref kind, ref boolean),
        "camera.recording" => d.Recording is { } r && Toggle(r, ref kind, ref boolean),
        "camera.snapshotRecording" => d.SnapshotRecording is { } sr && Toggle(sr, ref kind, ref boolean),
        "camera.nightVision" => Enum(d.NightVision, ref kind, ref text),
        "camera.nightVisionIllumination" => Enum(d.NightVisionIllumination, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveCameraImage(CanonicalContracts.CameraDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "camera.hdrMode" => d.HdrMode is { } hdr && Toggle(hdr, ref kind, ref boolean),
        "camera.imageFlipHorizontal" => d.ImageFlipHorizontal is { } fh && Toggle(fh, ref kind, ref boolean),
        "camera.imageFlipVertical" => d.ImageFlipVertical is { } fv && Toggle(fv, ref kind, ref boolean),
        "camera.imageRotation" => Number(d.ImageRotation, ref kind, ref number),
        "camera.frameRate" => Number(d.FrameRate, ref kind, ref number),
        "camera.pan" => Number(d.Pan, ref kind, ref number),
        "camera.tilt" => Number(d.Tilt, ref kind, ref number),
        "camera.zoom" => Number(d.Zoom, ref kind, ref number),
        "camera.ptzPreset" => OpenEnum(d.PtzPreset, ref kind, ref text),
        "camera.ptzMoving" => d.PtzMoving is { } pm && Toggle(pm, ref kind, ref boolean),
        "camera.light" => d.Light is { } light && Toggle(light, ref kind, ref boolean),
        "camera.lightBrightness" => Number(d.LightBrightness, ref kind, ref number),
        _ => false,
    };

    private static bool TryResolveCameraAudio(CanonicalContracts.CameraDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text) => key switch
    {
        "camera.microphoneMuted" => d.MicrophoneMuted is { } mm && Toggle(mm, ref kind, ref boolean),
        "camera.microphoneVolume" => Number(d.MicrophoneVolume, ref kind, ref number),
        "camera.microphoneAgc" => d.MicrophoneAgc is { } agc && Toggle(agc, ref kind, ref boolean),
        "camera.speakerMuted" => d.SpeakerMuted is { } sm && Toggle(sm, ref kind, ref boolean),
        "camera.speakerVolume" => Number(d.SpeakerVolume, ref kind, ref number),
        "camera.twoWayTalk" => Enum(d.TwoWayTalk, ref kind, ref text),
        "camera.statusLight" => d.StatusLight is { } sl && Toggle(sl, ref kind, ref boolean),
        "camera.statusLightBrightness" => Enum(d.StatusLightBrightness, ref kind, ref text),
        "camera.chimeEnabled" => d.ChimeEnabled is { } ce && Toggle(ce, ref kind, ref boolean),
        "camera.chimeSound" => OpenEnum(d.ChimeSound, ref kind, ref text),
        _ => false,
    };

    private static bool TryResolveSceneController(CanonicalContracts.SceneControllerDevice d, string key, ref CapabilityKind kind, ref bool boolean, ref double number) => key switch
    {
        "scenecontroller.batteryLevel" => Number(d.BatteryLevel, ref kind, ref number),
        "scenecontroller.batteryLow" => d.BatteryLow is { } b && Toggle(b, ref kind, ref boolean),
        "scenecontroller.lastUsedDial" => Number(d.LastUsedDial, ref kind, ref number),
        _ => false,
    };

    private bool TryResolveChannel(string channelRoot, int channelIndex, string member, ref CapabilityKind kind, ref bool boolean, ref double number, ref string? text)
    {
        if (!declaredChannelLists.TryGetValue(ChannelMemberKeys.ListKey(channelRoot), out var list)
            || !ChannelMemberDeclarations.IsDeclared(list, channelIndex, member)) return false;

        switch (Device)
        {
            case CanonicalContracts.SwitchDevice sw when channelRoot == "switch" && member == ChannelMemberDeclarations.IsOnMember:
                return sw.Channels.FirstOrDefault(channel => channel.Index == channelIndex) is { } switchChannel
                    && Toggle(switchChannel.IsOn, ref kind, ref boolean);

            case CanonicalContracts.OutletDevice outlet when channelRoot == "outlet":
                return outlet.Channels.FirstOrDefault(channel => channel.Index == channelIndex) is { } outletChannel
                    && member switch
                    {
                        "isOn" => Toggle(outletChannel.IsOn, ref kind, ref boolean),
                        "brightness" => Number(outletChannel.Brightness, ref kind, ref number),
                        _ => false,
                    };

            case CanonicalContracts.ApplianceDevice appliance when channelRoot == "appliance":
                return appliance.Channels?.FirstOrDefault(channel => channel.Index == channelIndex) is { } applianceChannel
                    && member switch
                    {
                        "isOn" => applianceChannel.IsOn is { } on && Toggle(on, ref kind, ref boolean),
                        "targetTemperature" => Number(applianceChannel.TargetTemperature, ref kind, ref number),
                        "currentTemperature" => Number(applianceChannel.CurrentTemperature, ref kind, ref number),
                        "temperatureLevel" => OpenEnum(applianceChannel.TemperatureLevel, ref kind, ref text),
                        _ => false,
                    };

            default:
                return false;
        }
    }

    internal static IReadOnlyList<int> ChannelIndices(CanonicalContracts.CanonicalDevice device) => device switch
    {
        CanonicalContracts.SwitchDevice d => d.Channels.Select(channel => channel.Index).ToArray(),
        CanonicalContracts.OutletDevice d => d.Channels.Select(channel => channel.Index).ToArray(),
        CanonicalContracts.ApplianceDevice d => d.Channels?.Select(channel => channel.Index).ToArray() ?? [],
        _ => [],
    };
}
