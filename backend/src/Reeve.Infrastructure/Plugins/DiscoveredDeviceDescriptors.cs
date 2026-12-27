using Reeve.PluginAbstractions;

using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Plugins;

internal static class DiscoveredDeviceDescriptors
{
    internal static CapabilityAvailabilityDescriptor? Build(TypedDiscoveredDevice device) =>
        Build(device, droppedOptionMetadata: null);

    internal static CapabilityAvailabilityDescriptor? Build(
        TypedDiscoveredDevice device, ICollection<string>? droppedOptionMetadata) => device switch
    {
        DiscoveredLightDevice light => Light(light),
        DiscoveredSwitchDevice sw => Switch(sw),
        DiscoveredOutletDevice outlet => Outlet(outlet),
        DiscoveredSensorDevice sensor => Sensor(sensor),
        DiscoveredClimateDevice climate => Climate(climate),
        DiscoveredCoverDevice cover => Cover(cover),
        DiscoveredLockDevice lockDev => Lock(lockDev),
        DiscoveredFanDevice fan => Fan(fan),
        DiscoveredSmokeCoDetectorDevice detector => SmokeCoDetector(detector),
        DiscoveredGasDetectorDevice gas => GasDetector(gas),
        DiscoveredValveDevice valve => Valve(valve),
        DiscoveredSirenDevice siren => Siren(siren),
        DiscoveredHumidifierDevice humidifier => Humidifier(humidifier),
        DiscoveredWaterHeaterDevice waterHeater => WaterHeater(waterHeater),
        DiscoveredVacuumDevice vacuum => Vacuum(vacuum, droppedOptionMetadata),
        DiscoveredMediaPlayerDevice media => MediaPlayer(media),
        DiscoveredAlarmControlPanelDevice alarmPanel => AlarmControlPanel(alarmPanel),
        DiscoveredSceneControllerDevice sceneController => SceneController(sceneController),
        DiscoveredCameraDevice camera => Camera(camera),
        DiscoveredChimeDevice chime => Chime(chime),
        DiscoveredApplianceDevice appliance => Appliance(appliance),
        DiscoveredAirPurifierDevice airPurifier => AirPurifier(airPurifier),
        DiscoveredEvChargerDevice evCharger => EvCharger(evCharger),
        _ => null,
    };

    private static CapabilityAvailabilityDescriptor Light(DiscoveredLightDevice light) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Light)
            .RequiredToggle("light.isOn", light.State)
            .Number("light.brightness", light.Brightness)
            .Number("light.colorTemperature", light.ColorTemperature)
            .Color("light.color", light.Color)
            .OpenEnum("light.effect", light.Effect)
            .Number("light.transition", light.Transition)
            .OpenEnum("light.colorMode", light.ColorMode)
            .Number("light.effectSpeed", light.EffectSpeed)
            .Toggle("light.musicMode", light.MusicMode)
            .OpenEnum("light.musicEffect", light.MusicEffect)
            .Build();

    private static CapabilityAvailabilityDescriptor Switch(DiscoveredSwitchDevice sw) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Switch)
            .Channels("switch.channels", sw.Channels)
            .Toggle("switch.backlight", sw.Backlight)
            .Enum("switch.powerOnBehavior", sw.PowerOnBehavior)
            .Enum("switch.childLock", sw.ChildLock)
            .OpenEnum("switch.indicatorMode", sw.IndicatorMode)
            .Build();

    private static CapabilityAvailabilityDescriptor Outlet(DiscoveredOutletDevice outlet) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Outlet)
            .Channels("outlet.channels", outlet.Channels)
            .Number("outlet.power.power", outlet.PowerWatts)
            .Number("outlet.power.energy", outlet.EnergyKWh)
            .Number("outlet.power.voltage", outlet.VoltageVolts)
            .Number("outlet.power.current", outlet.CurrentAmperes)
            .Toggle("outlet.backlight", outlet.Backlight)
            .Enum("outlet.powerOnBehavior", outlet.PowerOnBehavior)
            .Enum("outlet.childLock", outlet.ChildLock)
            .OpenEnum("outlet.indicatorMode", outlet.IndicatorMode)
            .Build();

    private static CapabilityAvailabilityDescriptor Sensor(DiscoveredSensorDevice sensor) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Sensor)
            .Number("sensor.temperature", sensor.Temperature)
            .Number("sensor.humidity", sensor.Humidity)
            .Number("sensor.illuminance", sensor.Illuminance)
            .Toggle("sensor.motionDetected", sensor.MotionDetected)
            .Toggle("sensor.batteryLow", sensor.BatteryLow)
            .Number("sensor.batteryLevel", sensor.BatteryLevel)
            .Toggle("sensor.contactOpen", sensor.ContactOpen)
            .Number("sensor.co2", sensor.Co2)
            .Number("sensor.voc", sensor.Voc)
            .Number("sensor.pm1", sensor.Pm1)
            .Number("sensor.pm25", sensor.Pm25)
            .Number("sensor.pm10", sensor.Pm10)
            .Number("sensor.formaldehyde", sensor.Formaldehyde)
            .Number("sensor.airQualityIndex", sensor.AirQualityIndex)
            .Number("sensor.soilMoisture", sensor.SoilMoisture)
            .Number("sensor.noise", sensor.Noise)
            .Number("sensor.uvIndex", sensor.UvIndex)
            .Number("sensor.power", sensor.Power)
            .Number("sensor.energy", sensor.Energy)
            .Number("sensor.voltage", sensor.Voltage)
            .Number("sensor.current", sensor.Current)
            .Toggle("sensor.occupancyDetected", sensor.OccupancyDetected)
            .Toggle("sensor.presenceDetected", sensor.PresenceDetected)
            .Toggle("sensor.leakDetected", sensor.LeakDetected)
            .Toggle("sensor.rainDetected", sensor.RainDetected)
            .Toggle("sensor.freezeDetected", sensor.FreezeDetected)
            .Toggle("sensor.vibrationDetected", sensor.VibrationDetected)
            .Toggle("sensor.tamperDetected", sensor.TamperDetected)
            .Toggle("sensor.gasDetected", sensor.GasDetected)
            .Number("sensor.pressure", sensor.Pressure)
            .Number("sensor.linkQuality", sensor.LinkQuality)
            .Number("sensor.flow", sensor.Flow)
            .Number("sensor.carbonMonoxide", sensor.CarbonMonoxide)
            .Number("sensor.nitrogenDioxide", sensor.NitrogenDioxide)
            .Number("sensor.ozone", sensor.Ozone)
            .Number("sensor.radon", sensor.Radon)
            .Number("sensor.energyPrice", sensor.EnergyPrice)
            .ReadOnlyText("sensor.energyPriceCurrency", sensor.EnergyPriceCurrency)
            .Build();

    private static CapabilityAvailabilityDescriptor Climate(DiscoveredClimateDevice climate) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Climate)
            .Number("climate.currentTemperature", climate.CurrentTemperature)
            .Number("climate.targetTemperature", climate.TargetTemperature)
            .Enum("climate.mode", climate.Mode)
            .Enum("climate.runningState", climate.RunningState)
            .Number("climate.localTemperatureCalibration", climate.LocalTemperatureCalibration)
            .Enum("climate.preset", climate.Preset)
            .Number("climate.position", climate.Position)
            .Toggle("climate.batteryLow", climate.BatteryLow)
            .Number("climate.batteryLevel", climate.BatteryLevel)
            .Text("climate.workdaysSchedule", climate.WorkdaysSchedule)
            .Text("climate.holidaysSchedule", climate.HolidaysSchedule)
            .Enum("climate.childLock", climate.ChildLock)
            .Enum("climate.awayMode", climate.AwayMode)
            .Enum("climate.autoLock", climate.AutoLock)
            .Enum("climate.windowDetection", climate.WindowDetection)
            .Number("climate.ecoTemperature", climate.EcoTemperature)
            .Number("climate.comfortTemperature", climate.ComfortTemperature)
            .Number("climate.awayPresetTemperature", climate.AwayPresetTemperature)
            .Number("climate.boostTime", climate.BoostTime)
            .Number("climate.awayPresetDays", climate.AwayPresetDays)
            .Enum("climate.week", climate.Week)
            .Number("climate.heatingSetpoint", climate.HeatingSetpoint)
            .Number("climate.coolingSetpoint", climate.CoolingSetpoint)
            .Number("climate.currentHumidity", climate.CurrentHumidity)
            .Number("climate.targetHumidity", climate.TargetHumidity)
            .Enum("climate.fanMode", climate.FanMode)
            .Enum("climate.swingMode", climate.SwingMode)
            .Enum("climate.swingHorizontalMode", climate.SwingHorizontalMode)
            .Build();

    private static CapabilityAvailabilityDescriptor Cover(DiscoveredCoverDevice cover) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Cover)
            .RequiredNumber("cover.position", cover.Position)
            .Enum("cover.state", cover.StateControl)
            .Toggle("cover.moving", cover.Moving)
            .Number("cover.tiltAngle", cover.TiltAngle)
            .Toggle("cover.batteryLow", cover.BatteryLow)
            .Number("cover.tiltPercent", cover.TiltPercent)
            .ReadOnlyEnum("cover.deviceClass", cover.DeviceClass)
            .Build();

    private static CapabilityAvailabilityDescriptor Lock(DiscoveredLockDevice lockDev) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Lock)
            .RequiredEnum("lock.lockState", lockDev.LockState)
            .Number("lock.batteryLevel", lockDev.BatteryLevel)
            .Toggle("lock.batteryLow", lockDev.BatteryLow)
            .ReadOnlyEnum("lock.doorState", lockDev.DoorState)
            .ReadOnlyText("lock.changedBy", lockDev.ChangedBy)
            .Build();

    private static CapabilityAvailabilityDescriptor Fan(DiscoveredFanDevice fan) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Fan)
            .RequiredToggle("fan.isOn", fan.State)
            .Enum("fan.fanMode", fan.FanMode)
            .Toggle("fan.oscillating", fan.Oscillating)
            .Toggle("fan.batteryLow", fan.BatteryLow)
            .Number("fan.percent", fan.SpeedPercent)
            .OpenEnum("fan.presetMode", fan.PresetMode)
            .Enum("fan.direction", fan.Direction)
            .Build();

    private static CapabilityAvailabilityDescriptor SmokeCoDetector(DiscoveredSmokeCoDetectorDevice detector) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.SmokeCoDetector)
            .Toggle("smokecodetector.smokeDetected", detector.Smoke)
            .Toggle("smokecodetector.coDetected", detector.CarbonMonoxide)
            .Number("smokecodetector.coPpm", detector.CoPpm)
            .Toggle("smokecodetector.testMode", detector.TestMode)
            .Number("smokecodetector.batteryLevel", detector.BatteryLevel)
            .Toggle("smokecodetector.batteryLow", detector.BatteryLow)
            .Toggle("smokecodetector.endOfLife", detector.EndOfLife)
            .Toggle("smokecodetector.faultDetected", detector.FaultDetected)
            .Toggle("smokecodetector.muted", detector.Muted)
            .Enum("smokecodetector.sensitivity", detector.Sensitivity)
            .Enum("smokecodetector.alarmState", detector.AlarmState)
            .Build();

    private static CapabilityAvailabilityDescriptor GasDetector(DiscoveredGasDetectorDevice gas) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.GasDetector)
            .Toggle("gasdetector.gasDetected", gas.GasDetected)
            .Number("gasdetector.gasConcentration", gas.GasConcentration)
            .Toggle("gasdetector.testMode", gas.TestMode)
            .Number("gasdetector.batteryLevel", gas.BatteryLevel)
            .Toggle("gasdetector.batteryLow", gas.BatteryLow)
            .Toggle("gasdetector.endOfLife", gas.EndOfLife)
            .Toggle("gasdetector.faultDetected", gas.FaultDetected)
            .Toggle("gasdetector.muted", gas.Muted)
            .Enum("gasdetector.sensitivity", gas.Sensitivity)
            .Enum("gasdetector.alarmState", gas.AlarmState)
            .Build();

    private static CapabilityAvailabilityDescriptor Valve(DiscoveredValveDevice valve) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Valve)
            .RequiredToggle("valve.isOpen", valve.IsOpen)
            .Enum("valve.state", valve.State)
            .Number("valve.position", valve.Position)
            .Toggle("valve.batteryLow", valve.BatteryLow)
            .Build();

    private static CapabilityAvailabilityDescriptor Siren(DiscoveredSirenDevice siren) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Siren)
            .RequiredToggle("siren.isOn", siren.IsOn)
            .OpenEnum("siren.tone", siren.Tone)
            .Number("siren.volume", siren.Volume)
            .Number("siren.duration", siren.Duration)
            .Toggle("siren.strobe", siren.Strobe)
            .Build();

    private static CapabilityAvailabilityDescriptor Chime(DiscoveredChimeDevice chime) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Chime)
            .RequiredEnum("chime.command", chime.Command)
            .OpenEnumWithOptions("chime.sound", chime.Sound)
            .Toggle("chime.enabled", chime.Enabled)
            .Build();

    private static CapabilityAvailabilityDescriptor Appliance(DiscoveredApplianceDevice appliance) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Appliance)
            .ReadOnlyEnum("appliance.deviceClass", appliance.DeviceClass)
            .ReadOnlyEnum("appliance.operationalState", appliance.OperationalState)
            .Enum("appliance.command", appliance.Command)
            .OpenEnumWithOptions("appliance.mode", appliance.Mode)
            .ReadOnlyText("appliance.phase", appliance.Phase)
            .ReadOnlyNumber("appliance.remainingTime", appliance.RemainingTime)
            .ReadOnlyText("appliance.error", appliance.Error)
            .Toggle("appliance.isOn", appliance.IsOn)
            .ApplianceChannels("appliance.channels", appliance.Channels)
            .Build();

    private static CapabilityAvailabilityDescriptor AirPurifier(DiscoveredAirPurifierDevice airPurifier) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.AirPurifier)
            .RequiredToggle("airpurifier.isOn", airPurifier.State)
            .Enum("airpurifier.fanMode", airPurifier.FanMode)
            .Toggle("airpurifier.oscillating", airPurifier.Oscillating)
            .Number("airpurifier.percent", airPurifier.SpeedPercent)
            .OpenEnum("airpurifier.presetMode", airPurifier.PresetMode)
            .Enum("airpurifier.direction", airPurifier.Direction)
            .ReadOnlyNumber("airpurifier.temperature", airPurifier.Temperature)
            .ReadOnlyNumber("airpurifier.humidity", airPurifier.Humidity)
            .ReadOnlyNumber("airpurifier.co2", airPurifier.Co2)
            .ReadOnlyNumber("airpurifier.voc", airPurifier.Voc)
            .ReadOnlyNumber("airpurifier.pm1", airPurifier.Pm1)
            .ReadOnlyNumber("airpurifier.pm25", airPurifier.Pm25)
            .ReadOnlyNumber("airpurifier.pm10", airPurifier.Pm10)
            .ReadOnlyNumber("airpurifier.formaldehyde", airPurifier.Formaldehyde)
            .ReadOnlyNumber("airpurifier.airQualityIndex", airPurifier.AirQualityIndex)
            .ReadOnlyEnum("airpurifier.airQuality", airPurifier.AirQuality)
            .ReadOnlyNumber("airpurifier.hepaFilterLife", airPurifier.HepaFilterLife)
            .ReadOnlyNumber("airpurifier.carbonFilterLife", airPurifier.CarbonFilterLife)
            .ReadOnlyEnum("airpurifier.hepaFilterChange", airPurifier.HepaFilterChange)
            .ReadOnlyEnum("airpurifier.carbonFilterChange", airPurifier.CarbonFilterChange)
            .Enum("airpurifier.command", airPurifier.Command)
            .Build();

    private static CapabilityAvailabilityDescriptor EvCharger(DiscoveredEvChargerDevice evCharger) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.EvCharger)
            .ReadOnlyEnum("evcharger.state", evCharger.State)
            .Toggle("evcharger.chargingEnabled", evCharger.ChargingEnabled)
            .Number("evcharger.maximumChargeCurrent", evCharger.MaximumChargeCurrent)
            .ReadOnlyNumber("evcharger.circuitCapacity", evCharger.CircuitCapacity)
            .ReadOnlyNumber("evcharger.sessionEnergy", evCharger.SessionEnergy)
            .ReadOnlyNumber("evcharger.sessionDuration", evCharger.SessionDuration)
            .ReadOnlyNumber("evcharger.power", evCharger.Power)
            .ReadOnlyNumber("evcharger.energy", evCharger.Energy)
            .OpenEnum("evcharger.mode", evCharger.Mode)
            .ReadOnlyText("evcharger.fault", evCharger.Fault)
            .ReadOnlyNumber("evcharger.stateOfCharge", evCharger.StateOfCharge)
            .Build();

    private static CapabilityAvailabilityDescriptor Humidifier(DiscoveredHumidifierDevice humidifier) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Humidifier)
            .RequiredToggle("humidifier.isOn", humidifier.IsOn)
            .Number("humidifier.currentHumidity", humidifier.CurrentHumidity)
            .Number("humidifier.targetHumidity", humidifier.TargetHumidity)
            .OpenEnum("humidifier.mode", humidifier.Mode)
            .ReadOnlyEnum("humidifier.deviceClass", humidifier.DeviceClass)
            .Toggle("humidifier.batteryLow", humidifier.BatteryLow)
            .Build();

    private static CapabilityAvailabilityDescriptor WaterHeater(DiscoveredWaterHeaterDevice waterHeater) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.WaterHeater)
            .RequiredToggle("waterheater.isOn", waterHeater.IsOn)
            .Number("waterheater.currentTemperature", waterHeater.CurrentTemperature)
            .Number("waterheater.targetTemperature", waterHeater.TargetTemperature)
            .OpenEnum("waterheater.mode", waterHeater.Mode)
            .Toggle("waterheater.awayMode", waterHeater.AwayMode)
            .Toggle("waterheater.boost", waterHeater.Boost)
            .Number("waterheater.boostDuration", waterHeater.BoostDuration)
            .Build();

    private static CapabilityAvailabilityDescriptor Vacuum(DiscoveredVacuumDevice vacuum, ICollection<string>? droppedOptionMetadata)
    {
        var declarations = new DiscoveredFeatureDeclarations(CanonicalDeviceType.Vacuum)
            .ReadOnlyEnum("vacuum.activity", vacuum.Activity)
            .Enum("vacuum.command", vacuum.Command)
            .OpenEnumWithOptions("vacuum.fanSpeed", vacuum.FanSpeed)
            .Number("vacuum.batteryLevel", vacuum.BatteryLevel)
            .TokenSet("vacuum.selectedAreas", vacuum.SelectedAreas)
            .ReadOnlyOpenEnumWithOptions("vacuum.currentArea", vacuum.CurrentArea);
        foreach (var drop in declarations.DroppedOptionMetadata) droppedOptionMetadata?.Add(drop);
        return declarations.Build();
    }

    private static CapabilityAvailabilityDescriptor MediaPlayer(DiscoveredMediaPlayerDevice media) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.MediaPlayer)
            .Toggle("mediaplayer.isOn", media.IsOn)
            .Enum("mediaplayer.state", media.State)
            .Number("mediaplayer.volume", media.Volume)
            .Toggle("mediaplayer.isMuted", media.IsMuted)
            .OpenEnum("mediaplayer.source", media.Source)
            .OpenEnum("mediaplayer.soundMode", media.SoundMode)
            .Text("mediaplayer.mediaTitle", media.MediaTitle)
            .Text("mediaplayer.mediaArtist", media.MediaArtist)
            .Enum("mediaplayer.command", media.Command)
            .Number("mediaplayer.position", media.Position)
            .ReadOnlyNumber("mediaplayer.duration", media.Duration)
            .Build();

    private static CapabilityAvailabilityDescriptor AlarmControlPanel(DiscoveredAlarmControlPanelDevice alarmPanel) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.AlarmControlPanel)
            .RequiredEnum("alarmcontrolpanel.state", alarmPanel.State)
            .Toggle("alarmcontrolpanel.batteryLow", alarmPanel.BatteryLow)
            .Build();

    private static CapabilityAvailabilityDescriptor SceneController(DiscoveredSceneControllerDevice sceneController) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.SceneController)
            .Number("scenecontroller.batteryLevel", sceneController.BatteryLevel)
            .Toggle("scenecontroller.batteryLow", sceneController.BatteryLow)
            .Number("scenecontroller.lastUsedDial", sceneController.LastUsedDial)
            .ReadOnlyChannels("scenecontroller.channels", sceneController.Channels)
            .Build();

    private static CapabilityAvailabilityDescriptor Camera(DiscoveredCameraDevice camera) =>
        new DiscoveredFeatureDeclarations(CanonicalDeviceType.Camera)
            .Enum("camera.streamState", camera.StreamState)
            .Toggle("camera.motion", camera.Motion)
            .Toggle("camera.motionDetection", camera.MotionDetection)
            .Number("camera.motionSensitivity", camera.MotionSensitivity)
            .Toggle("camera.privacyShutter", camera.PrivacyShutter)
            .Toggle("camera.livestreamPrivacy", camera.LivestreamPrivacy)
            .Toggle("camera.recordingPrivacy", camera.RecordingPrivacy)
            .Toggle("camera.recording", camera.Recording)
            .Toggle("camera.snapshotRecording", camera.SnapshotRecording)
            .Enum("camera.nightVision", camera.NightVision)
            .Enum("camera.nightVisionIllumination", camera.NightVisionIllumination)
            .Toggle("camera.hdrMode", camera.HdrMode)
            .Toggle("camera.imageFlipHorizontal", camera.ImageFlipHorizontal)
            .Toggle("camera.imageFlipVertical", camera.ImageFlipVertical)
            .Number("camera.imageRotation", camera.ImageRotation)
            .Number("camera.frameRate", camera.FrameRate)
            .Number("camera.pan", camera.Pan)
            .Number("camera.tilt", camera.Tilt)
            .Number("camera.zoom", camera.Zoom)
            .OpenEnum("camera.ptzPreset", camera.PtzPreset)
            .Toggle("camera.ptzMoving", camera.PtzMoving)
            .Toggle("camera.microphoneMuted", camera.MicrophoneMuted)
            .Number("camera.microphoneVolume", camera.MicrophoneVolume)
            .Toggle("camera.microphoneAgc", camera.MicrophoneAgc)
            .Toggle("camera.speakerMuted", camera.SpeakerMuted)
            .Number("camera.speakerVolume", camera.SpeakerVolume)
            .Enum("camera.twoWayTalk", camera.TwoWayTalk)
            .Toggle("camera.statusLight", camera.StatusLight)
            .Enum("camera.statusLightBrightness", camera.StatusLightBrightness)
            .Toggle("camera.chimeEnabled", camera.ChimeEnabled)
            .OpenEnum("camera.chimeSound", camera.ChimeSound)
            .Toggle("camera.light", camera.Light)
            .Number("camera.lightBrightness", camera.LightBrightness)
            .Build();
}
