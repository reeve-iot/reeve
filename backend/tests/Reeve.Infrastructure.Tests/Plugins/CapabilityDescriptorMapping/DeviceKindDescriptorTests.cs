using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.CapabilityDescriptorMapping;

public sealed class DeviceKindDescriptorTests
{
    private static DiscoveredToggleFeature Toggle(bool controllable) => new("state", "State", controllable);
    private static DiscoveredNumericFeature Numeric(bool controllable) => new("metric", "Metric", controllable, 0, 100, 1, null);
    private static DiscoveredEnumFeature Enum(bool controllable) => new("mode", "Mode", controllable, ["vendor-a", "vendor-b"]);
    private static DiscoveredTextFeature Text(bool controllable) => new("text", "Text", controllable);
    private static DiscoveredColorFeature Color(bool controllable) => new("r", "g", "b", "Color", controllable);
    private static DiscoveredTokenSetFeature TokenSet(bool controllable) => new("areas", "Areas", controllable, ["kitchen", "hall"]);

    public static TheoryData<string, bool> EveryDeviceKind()
    {
        var data = new TheoryData<string, bool>();
        foreach (var kind in Expected.Keys)
        {
            data.Add(kind, true);
            data.Add(kind, false);
        }
        return data;
    }

    private static readonly Dictionary<string, (string Key, CapabilityKind Kind, bool ReadOnly)[]> Expected = new()
    {
        ["cover"] =
        [
            ("cover.position", CapabilityKind.Number, false),
            ("cover.state", CapabilityKind.Enum, false),
            ("cover.moving", CapabilityKind.Toggle, false),
            ("cover.tiltAngle", CapabilityKind.Number, false),
            ("cover.batteryLow", CapabilityKind.Toggle, false),
            ("cover.tiltPercent", CapabilityKind.Number, false),
            ("cover.deviceClass", CapabilityKind.Enum, true),
        ],
        ["gas"] =
        [
            ("gasdetector.gasDetected", CapabilityKind.Toggle, false),
            ("gasdetector.gasConcentration", CapabilityKind.Number, false),
            ("gasdetector.testMode", CapabilityKind.Toggle, false),
            ("gasdetector.batteryLevel", CapabilityKind.Number, false),
            ("gasdetector.batteryLow", CapabilityKind.Toggle, false),
            ("gasdetector.endOfLife", CapabilityKind.Toggle, false),
            ("gasdetector.faultDetected", CapabilityKind.Toggle, false),
            ("gasdetector.muted", CapabilityKind.Toggle, false),
            ("gasdetector.sensitivity", CapabilityKind.Enum, false),
            ("gasdetector.alarmState", CapabilityKind.Enum, false),
        ],
        ["valve"] =
        [
            ("valve.isOpen", CapabilityKind.Toggle, false),
            ("valve.state", CapabilityKind.Enum, false),
            ("valve.position", CapabilityKind.Number, false),
            ("valve.batteryLow", CapabilityKind.Toggle, false),
        ],
        ["siren"] =
        [
            ("siren.isOn", CapabilityKind.Toggle, false),
            ("siren.tone", CapabilityKind.OpenEnum, false),
            ("siren.volume", CapabilityKind.Number, false),
            ("siren.duration", CapabilityKind.Number, false),
            ("siren.strobe", CapabilityKind.Toggle, false),
        ],
        ["humidifier"] =
        [
            ("humidifier.isOn", CapabilityKind.Toggle, false),
            ("humidifier.currentHumidity", CapabilityKind.Number, false),
            ("humidifier.targetHumidity", CapabilityKind.Number, false),
            ("humidifier.mode", CapabilityKind.OpenEnum, false),
            ("humidifier.deviceClass", CapabilityKind.Enum, true),
            ("humidifier.batteryLow", CapabilityKind.Toggle, false),
        ],
        ["waterheater"] =
        [
            ("waterheater.isOn", CapabilityKind.Toggle, false),
            ("waterheater.currentTemperature", CapabilityKind.Number, false),
            ("waterheater.targetTemperature", CapabilityKind.Number, false),
            ("waterheater.mode", CapabilityKind.OpenEnum, false),
            ("waterheater.awayMode", CapabilityKind.Toggle, false),
            ("waterheater.boost", CapabilityKind.Toggle, false),
            ("waterheater.boostDuration", CapabilityKind.Number, false),
        ],
        ["alarmpanel"] =
        [
            ("alarmcontrolpanel.state", CapabilityKind.Enum, false),
            ("alarmcontrolpanel.batteryLow", CapabilityKind.Toggle, false),
        ],
        ["camera"] =
        [
            ("camera.streamState", CapabilityKind.Enum, false),
            ("camera.motion", CapabilityKind.Toggle, false),
            ("camera.motionDetection", CapabilityKind.Toggle, false),
            ("camera.motionSensitivity", CapabilityKind.Number, false),
            ("camera.privacyShutter", CapabilityKind.Toggle, false),
            ("camera.livestreamPrivacy", CapabilityKind.Toggle, false),
            ("camera.recordingPrivacy", CapabilityKind.Toggle, false),
            ("camera.recording", CapabilityKind.Toggle, false),
            ("camera.snapshotRecording", CapabilityKind.Toggle, false),
            ("camera.nightVision", CapabilityKind.Enum, false),
            ("camera.nightVisionIllumination", CapabilityKind.Enum, false),
            ("camera.hdrMode", CapabilityKind.Toggle, false),
            ("camera.imageFlipHorizontal", CapabilityKind.Toggle, false),
            ("camera.imageFlipVertical", CapabilityKind.Toggle, false),
            ("camera.imageRotation", CapabilityKind.Number, false),
            ("camera.frameRate", CapabilityKind.Number, false),
            ("camera.pan", CapabilityKind.Number, false),
            ("camera.tilt", CapabilityKind.Number, false),
            ("camera.zoom", CapabilityKind.Number, false),
            ("camera.ptzPreset", CapabilityKind.OpenEnum, false),
            ("camera.ptzMoving", CapabilityKind.Toggle, false),
            ("camera.microphoneMuted", CapabilityKind.Toggle, false),
            ("camera.microphoneVolume", CapabilityKind.Number, false),
            ("camera.microphoneAgc", CapabilityKind.Toggle, false),
            ("camera.speakerMuted", CapabilityKind.Toggle, false),
            ("camera.speakerVolume", CapabilityKind.Number, false),
            ("camera.twoWayTalk", CapabilityKind.Enum, false),
            ("camera.statusLight", CapabilityKind.Toggle, false),
            ("camera.statusLightBrightness", CapabilityKind.Enum, false),
            ("camera.chimeEnabled", CapabilityKind.Toggle, false),
            ("camera.chimeSound", CapabilityKind.OpenEnum, false),
            ("camera.light", CapabilityKind.Toggle, false),
            ("camera.lightBrightness", CapabilityKind.Number, false),
        ],
        ["light"] =
        [
            ("light.isOn", CapabilityKind.Toggle, false),
            ("light.brightness", CapabilityKind.Number, false),
            ("light.colorTemperature", CapabilityKind.Number, false),
            ("light.color", CapabilityKind.Color, false),
            ("light.effect", CapabilityKind.OpenEnum, false),
            ("light.transition", CapabilityKind.Number, false),
            ("light.colorMode", CapabilityKind.OpenEnum, false),
            ("light.effectSpeed", CapabilityKind.Number, false),
            ("light.musicMode", CapabilityKind.Toggle, false),
            ("light.musicEffect", CapabilityKind.OpenEnum, false),
        ],
        ["switch"] =
        [
            ("switch.channels", CapabilityKind.Channel, false),
            ("switch.backlight", CapabilityKind.Toggle, false),
            ("switch.powerOnBehavior", CapabilityKind.Enum, false),
            ("switch.childLock", CapabilityKind.Enum, false),
            ("switch.indicatorMode", CapabilityKind.OpenEnum, false),
        ],
        ["outlet"] =
        [
            ("outlet.channels", CapabilityKind.Channel, false),
            ("outlet.power.power", CapabilityKind.Number, false),
            ("outlet.power.energy", CapabilityKind.Number, false),
            ("outlet.power.voltage", CapabilityKind.Number, false),
            ("outlet.power.current", CapabilityKind.Number, false),
            ("outlet.backlight", CapabilityKind.Toggle, false),
            ("outlet.powerOnBehavior", CapabilityKind.Enum, false),
            ("outlet.childLock", CapabilityKind.Enum, false),
            ("outlet.indicatorMode", CapabilityKind.OpenEnum, false),
        ],
        ["sensor"] =
        [
            ("sensor.temperature", CapabilityKind.Number, false),
            ("sensor.humidity", CapabilityKind.Number, false),
            ("sensor.illuminance", CapabilityKind.Number, false),
            ("sensor.motionDetected", CapabilityKind.Toggle, false),
            ("sensor.batteryLow", CapabilityKind.Toggle, false),
            ("sensor.batteryLevel", CapabilityKind.Number, false),
            ("sensor.contactOpen", CapabilityKind.Toggle, false),
            ("sensor.co2", CapabilityKind.Number, false),
            ("sensor.voc", CapabilityKind.Number, false),
            ("sensor.pm1", CapabilityKind.Number, false),
            ("sensor.pm25", CapabilityKind.Number, false),
            ("sensor.pm10", CapabilityKind.Number, false),
            ("sensor.formaldehyde", CapabilityKind.Number, false),
            ("sensor.airQualityIndex", CapabilityKind.Number, false),
            ("sensor.soilMoisture", CapabilityKind.Number, false),
            ("sensor.noise", CapabilityKind.Number, false),
            ("sensor.uvIndex", CapabilityKind.Number, false),
            ("sensor.power", CapabilityKind.Number, false),
            ("sensor.energy", CapabilityKind.Number, false),
            ("sensor.voltage", CapabilityKind.Number, false),
            ("sensor.current", CapabilityKind.Number, false),
            ("sensor.occupancyDetected", CapabilityKind.Toggle, false),
            ("sensor.presenceDetected", CapabilityKind.Toggle, false),
            ("sensor.leakDetected", CapabilityKind.Toggle, false),
            ("sensor.rainDetected", CapabilityKind.Toggle, false),
            ("sensor.freezeDetected", CapabilityKind.Toggle, false),
            ("sensor.vibrationDetected", CapabilityKind.Toggle, false),
            ("sensor.tamperDetected", CapabilityKind.Toggle, false),
            ("sensor.gasDetected", CapabilityKind.Toggle, false),
            ("sensor.pressure", CapabilityKind.Number, false),
            ("sensor.linkQuality", CapabilityKind.Number, false),
            ("sensor.flow", CapabilityKind.Number, false),
            ("sensor.carbonMonoxide", CapabilityKind.Number, false),
            ("sensor.nitrogenDioxide", CapabilityKind.Number, false),
            ("sensor.ozone", CapabilityKind.Number, false),
            ("sensor.radon", CapabilityKind.Number, false),
            ("sensor.energyPrice", CapabilityKind.Number, false),
            ("sensor.energyPriceCurrency", CapabilityKind.Text, true),
        ],
        ["climate"] =
        [
            ("climate.currentTemperature", CapabilityKind.Number, false),
            ("climate.targetTemperature", CapabilityKind.Number, false),
            ("climate.mode", CapabilityKind.Enum, false),
            ("climate.runningState", CapabilityKind.Enum, false),
            ("climate.localTemperatureCalibration", CapabilityKind.Number, false),
            ("climate.preset", CapabilityKind.Enum, false),
            ("climate.position", CapabilityKind.Number, false),
            ("climate.batteryLow", CapabilityKind.Toggle, false),
            ("climate.batteryLevel", CapabilityKind.Number, false),
            ("climate.workdaysSchedule", CapabilityKind.Text, false),
            ("climate.holidaysSchedule", CapabilityKind.Text, false),
            ("climate.childLock", CapabilityKind.Enum, false),
            ("climate.awayMode", CapabilityKind.Enum, false),
            ("climate.autoLock", CapabilityKind.Enum, false),
            ("climate.windowDetection", CapabilityKind.Enum, false),
            ("climate.ecoTemperature", CapabilityKind.Number, false),
            ("climate.comfortTemperature", CapabilityKind.Number, false),
            ("climate.awayPresetTemperature", CapabilityKind.Number, false),
            ("climate.boostTime", CapabilityKind.Number, false),
            ("climate.awayPresetDays", CapabilityKind.Number, false),
            ("climate.week", CapabilityKind.Enum, false),
            ("climate.heatingSetpoint", CapabilityKind.Number, false),
            ("climate.coolingSetpoint", CapabilityKind.Number, false),
            ("climate.currentHumidity", CapabilityKind.Number, false),
            ("climate.targetHumidity", CapabilityKind.Number, false),
            ("climate.fanMode", CapabilityKind.Enum, false),
            ("climate.swingMode", CapabilityKind.Enum, false),
            ("climate.swingHorizontalMode", CapabilityKind.Enum, false),
        ],
        ["lock"] =
        [
            ("lock.lockState", CapabilityKind.Enum, false),
            ("lock.batteryLevel", CapabilityKind.Number, false),
            ("lock.batteryLow", CapabilityKind.Toggle, false),
            ("lock.doorState", CapabilityKind.Enum, true),
            ("lock.changedBy", CapabilityKind.Text, true),
        ],
        ["fan"] =
        [
            ("fan.isOn", CapabilityKind.Toggle, false),
            ("fan.fanMode", CapabilityKind.Enum, false),
            ("fan.oscillating", CapabilityKind.Toggle, false),
            ("fan.batteryLow", CapabilityKind.Toggle, false),
            ("fan.percent", CapabilityKind.Number, false),
            ("fan.presetMode", CapabilityKind.OpenEnum, false),
            ("fan.direction", CapabilityKind.Enum, false),
        ],
        ["smoke"] =
        [
            ("smokecodetector.smokeDetected", CapabilityKind.Toggle, false),
            ("smokecodetector.coDetected", CapabilityKind.Toggle, false),
            ("smokecodetector.coPpm", CapabilityKind.Number, false),
            ("smokecodetector.testMode", CapabilityKind.Toggle, false),
            ("smokecodetector.batteryLevel", CapabilityKind.Number, false),
            ("smokecodetector.batteryLow", CapabilityKind.Toggle, false),
            ("smokecodetector.endOfLife", CapabilityKind.Toggle, false),
            ("smokecodetector.faultDetected", CapabilityKind.Toggle, false),
            ("smokecodetector.muted", CapabilityKind.Toggle, false),
            ("smokecodetector.sensitivity", CapabilityKind.Enum, false),
            ("smokecodetector.alarmState", CapabilityKind.Enum, false),
        ],
        ["vacuum"] =
        [
            ("vacuum.activity", CapabilityKind.Enum, true),
            ("vacuum.command", CapabilityKind.Enum, false),
            ("vacuum.fanSpeed", CapabilityKind.OpenEnum, false),
            ("vacuum.batteryLevel", CapabilityKind.Number, false),
            ("vacuum.selectedAreas", CapabilityKind.TokenSet, false),
            ("vacuum.currentArea", CapabilityKind.OpenEnum, true),
        ],
        ["chime"] =
        [
            ("chime.command", CapabilityKind.Enum, false),
            ("chime.sound", CapabilityKind.OpenEnum, false),
            ("chime.enabled", CapabilityKind.Toggle, false),
        ],
        ["appliance"] =
        [
            ("appliance.deviceClass", CapabilityKind.Enum, true),
            ("appliance.operationalState", CapabilityKind.Enum, true),
            ("appliance.command", CapabilityKind.Enum, false),
            ("appliance.mode", CapabilityKind.OpenEnum, false),
            ("appliance.phase", CapabilityKind.Text, true),
            ("appliance.remainingTime", CapabilityKind.Number, true),
            ("appliance.error", CapabilityKind.Text, true),
            ("appliance.isOn", CapabilityKind.Toggle, false),
        ],
        ["airpurifier"] =
        [
            ("airpurifier.isOn", CapabilityKind.Toggle, false),
            ("airpurifier.fanMode", CapabilityKind.Enum, false),
            ("airpurifier.oscillating", CapabilityKind.Toggle, false),
            ("airpurifier.percent", CapabilityKind.Number, false),
            ("airpurifier.presetMode", CapabilityKind.OpenEnum, false),
            ("airpurifier.direction", CapabilityKind.Enum, false),
            ("airpurifier.temperature", CapabilityKind.Number, true),
            ("airpurifier.humidity", CapabilityKind.Number, true),
            ("airpurifier.co2", CapabilityKind.Number, true),
            ("airpurifier.voc", CapabilityKind.Number, true),
            ("airpurifier.pm1", CapabilityKind.Number, true),
            ("airpurifier.pm25", CapabilityKind.Number, true),
            ("airpurifier.pm10", CapabilityKind.Number, true),
            ("airpurifier.formaldehyde", CapabilityKind.Number, true),
            ("airpurifier.airQualityIndex", CapabilityKind.Number, true),
            ("airpurifier.airQuality", CapabilityKind.Enum, true),
            ("airpurifier.hepaFilterLife", CapabilityKind.Number, true),
            ("airpurifier.carbonFilterLife", CapabilityKind.Number, true),
            ("airpurifier.hepaFilterChange", CapabilityKind.Enum, true),
            ("airpurifier.carbonFilterChange", CapabilityKind.Enum, true),
            ("airpurifier.command", CapabilityKind.Enum, false),
        ],
        ["mediaplayer"] =
        [
            ("mediaplayer.isOn", CapabilityKind.Toggle, false),
            ("mediaplayer.state", CapabilityKind.Enum, false),
            ("mediaplayer.volume", CapabilityKind.Number, false),
            ("mediaplayer.isMuted", CapabilityKind.Toggle, false),
            ("mediaplayer.source", CapabilityKind.OpenEnum, false),
            ("mediaplayer.soundMode", CapabilityKind.OpenEnum, false),
            ("mediaplayer.mediaTitle", CapabilityKind.Text, false),
            ("mediaplayer.mediaArtist", CapabilityKind.Text, false),
            ("mediaplayer.command", CapabilityKind.Enum, false),
            ("mediaplayer.position", CapabilityKind.Number, false),
            ("mediaplayer.duration", CapabilityKind.Number, true),
        ],
        ["evcharger"] =
        [
            ("evcharger.state", CapabilityKind.Enum, true),
            ("evcharger.chargingEnabled", CapabilityKind.Toggle, false),
            ("evcharger.maximumChargeCurrent", CapabilityKind.Number, false),
            ("evcharger.circuitCapacity", CapabilityKind.Number, true),
            ("evcharger.sessionEnergy", CapabilityKind.Number, true),
            ("evcharger.sessionDuration", CapabilityKind.Number, true),
            ("evcharger.power", CapabilityKind.Number, true),
            ("evcharger.energy", CapabilityKind.Number, true),
            ("evcharger.mode", CapabilityKind.OpenEnum, false),
            ("evcharger.fault", CapabilityKind.Text, true),
            ("evcharger.stateOfCharge", CapabilityKind.Number, true),
        ],
        ["scenecontroller"] =
        [
            ("scenecontroller.batteryLevel", CapabilityKind.Number, false),
            ("scenecontroller.batteryLow", CapabilityKind.Toggle, false),
            ("scenecontroller.channels", CapabilityKind.Channel, true),
        ],
    };

    private static readonly Dictionary<string, (DeviceType Type, string[] RequiredKeys)> Minimal = new()
    {
        ["cover"] = (DeviceType.Cover, ["cover.position"]),
        ["gas"] = (DeviceType.GasDetector, []),
        ["valve"] = (DeviceType.Valve, ["valve.isOpen"]),
        ["siren"] = (DeviceType.Siren, ["siren.isOn"]),
        ["humidifier"] = (DeviceType.Humidifier, ["humidifier.isOn"]),
        ["waterheater"] = (DeviceType.WaterHeater, ["waterheater.isOn"]),
        ["alarmpanel"] = (DeviceType.AlarmControlPanel, ["alarmcontrolpanel.state"]),
        ["camera"] = (DeviceType.Camera, []),
        ["light"] = (DeviceType.Light, ["light.isOn"]),
        ["switch"] = (DeviceType.Switch, []),
        ["outlet"] = (DeviceType.Outlet, []),
        ["sensor"] = (DeviceType.Sensor, []),
        ["climate"] = (DeviceType.Climate, []),
        ["lock"] = (DeviceType.Lock, ["lock.lockState"]),
        ["fan"] = (DeviceType.Fan, ["fan.isOn"]),
        ["smoke"] = (DeviceType.SmokeCoDetector, []),
        ["vacuum"] = (DeviceType.Vacuum, []),
        ["chime"] = (DeviceType.Chime, ["chime.command"]),
        ["airpurifier"] = (DeviceType.AirPurifier, ["airpurifier.isOn"]),
        ["appliance"] = (DeviceType.Appliance, []),
        ["mediaplayer"] = (DeviceType.MediaPlayer, []),
        ["evcharger"] = (DeviceType.EvCharger, []),
        ["scenecontroller"] = (DeviceType.SceneController, []),
    };

    [Theory]
    [MemberData(nameof(EveryDeviceKind))]
    public void A_device_reporting_every_feature_declares_each_one_with_its_kind_and_controllability(string kind, bool controllable)
    {
        var descriptor = DiscoveredDeviceDescriptors.Build(FullyFeatured(kind, controllable));

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(Minimal[kind].Type);
        descriptor.Capabilities.Select(c => (c.Key, c.Kind, c.Controllable)).Should().Equal(
            Expected[kind].Select(e => (e.Key, e.Kind, controllable && !e.ReadOnly)));
    }

    [Theory]
    [MemberData(nameof(EveryDeviceKind))]
    public void A_device_reporting_only_its_required_features_declares_nothing_else(string kind, bool controllable)
    {
        var descriptor = DiscoveredDeviceDescriptors.Build(Bare(kind, controllable));

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(Minimal[kind].Type);
        descriptor.Capabilities.Select(c => c.Key).Should().Equal(Minimal[kind].RequiredKeys);
    }

    public static TheoryData<string> DevicesMissingARequiredFeature() =>
        new(MissingRequiredFeature.Keys);

    private static readonly Dictionary<string, TypedDiscoveredDevice> MissingRequiredFeature = new()
    {
        ["light.isOn"] = new DiscoveredLightDevice("light", "Light", null, State: null!),
        ["cover.position"] = new DiscoveredCoverDevice("cover", "Cover", null, null!),
        ["lock.lockState"] = new DiscoveredLockDevice("lock", "Lock", null, LockState: null!),
        ["fan.isOn"] = new DiscoveredFanDevice("fan", "Fan", null, State: null!),
        ["valve.isOpen"] = new DiscoveredValveDevice("valve", "Valve", null, null!),
        ["siren.isOn"] = new DiscoveredSirenDevice("siren", "Siren", null, null!),
        ["chime.command"] = new DiscoveredChimeDevice("chime", "Chime", null, null!),
        ["airpurifier.isOn"] = new DiscoveredAirPurifierDevice("airpurifier", "Air purifier", null, State: null!),
        ["humidifier.isOn"] = new DiscoveredHumidifierDevice("humidifier", "Humidifier", null, null!),
        ["waterheater.isOn"] = new DiscoveredWaterHeaterDevice("waterheater", "Water heater", null, null!),
        ["alarmcontrolpanel.state"] = new DiscoveredAlarmControlPanelDevice("alarmpanel", "Alarm", null, null!),
    };

    [Theory]
    [MemberData(nameof(DevicesMissingARequiredFeature))]
    public void A_device_missing_a_feature_its_kind_requires_is_refused_naming_that_feature(string requiredKey)
    {
        var build = () => DiscoveredDeviceDescriptors.Build(MissingRequiredFeature[requiredKey]);

        build.Should().Throw<ArgumentException>().WithMessage($"*'{requiredKey}'*");
    }

    [Fact]
    public void An_enum_whose_vendor_values_match_no_canonical_token_offers_the_whole_canonical_set()
    {
        var narrowed = new DiscoveredValveDevice("v", "Valve", null, Toggle(true),
            State: new DiscoveredEnumFeature("state", "State", true, ["closing", "vendor-only"]));
        var unmatched = new DiscoveredValveDevice("v", "Valve", null, Toggle(true), State: Enum(true));

        var narrowedTokens = DiscoveredDeviceDescriptors.Build(narrowed)!
            .Capabilities.Single(c => c.Key == "valve.state").AllowedTokens;
        var fullTokens = DiscoveredDeviceDescriptors.Build(unmatched)!
            .Capabilities.Single(c => c.Key == "valve.state").AllowedTokens;

        narrowedTokens.Should().Equal("closing");
        fullTokens.Should().Equal("opening", "closing", "stopped");
    }

    [Fact]
    public void An_EV_charger_reports_its_state_without_declaring_any_feature_it_lacks()
    {
        var descriptor = DiscoveredDeviceDescriptors.Build(new DiscoveredEvChargerDevice("charger", "Charger", null,
            State: new DiscoveredEnumFeature("state", "State", false, ["plugged_in_charging", "vendor-only"]),
            ChargingEnabled: Toggle(true)))!;

        descriptor.DeviceType.Should().Be(DeviceType.EvCharger);
        descriptor.Capabilities.Select(c => (c.Key, c.Controllable)).Should().Equal(
            ("evcharger.state", false), ("evcharger.chargingEnabled", true));
        descriptor.Capabilities[0].AllowedTokens.Should().Equal("plugged_in_charging");
    }

    [Fact]
    public void An_outlet_channel_declares_its_brightness_range_beside_isOn()
    {
        var outlet = new DiscoveredOutletDevice("outlet", "Outlet", null,
            Channels:
            [
                new DiscoveredSwitchChannel(0, "Plug", "s0", true)
                {
                    Members = [new DiscoveredChannelMember("brightness", "b0", "Brightness", true, 0, 80, 1)],
                },
            ]);

        var channels = DiscoveredDeviceDescriptors.Build(outlet)!.Capabilities.Single(c => c.Key == "outlet.channels");

        channels.Controllable.Should().BeTrue();
        channels.Channels!.Single().Members.Should().BeEquivalentTo(new[]
        {
            new ChannelMemberDeclaration("isOn", true),
            new ChannelMemberDeclaration("brightness", true, 0, 80, 1),
        });
    }

    [Fact]
    public void A_switch_channel_declaring_a_member_the_switch_does_not_list_is_refused()
    {
        var gang = new DiscoveredSwitchDevice("switch", "Switch", null,
            Channels:
            [
                new DiscoveredSwitchChannel(0, "One", "s0", true)
                {
                    Members = [new DiscoveredChannelMember("brightness", "b0", "Brightness", true, 0, 100, 1)],
                },
            ]);

        var build = () => DiscoveredDeviceDescriptors.Build(gang);

        build.Should().Throw<ArgumentException>().WithMessage("*brightness*");
    }

    [Fact]
    public void An_appliance_cabinet_declares_only_the_members_it_lists_and_controls_only_the_ones_it_can_set()
    {
        var fridge = new DiscoveredApplianceDevice("fridge", "Fridge", null)
        {
            Channels =
            [
                new DiscoveredApplianceChannel(0, "Fridge")
                {
                    Members =
                    [
                        new DiscoveredChannelMember("targetTemperature", "t0", "Target", true, 2, 8, 1),
                        new DiscoveredChannelMember("currentTemperature", "c0", "Current", false),
                    ],
                },
            ],
        };

        var channels = DiscoveredDeviceDescriptors.Build(fridge)!.Capabilities.Single(c => c.Key == "appliance.channels");
        var cabinet = channels.Channels!.Single();

        cabinet.Members!.Select(m => (m.Member, m.Controllable)).Should().Equal(("targetTemperature", true), ("currentTemperature", false));
        cabinet.Controllable.Should().BeFalse("the cabinet declares no isOn, so it has no power to switch");
        channels.Controllable.Should().BeTrue("one of its members can be set");
    }

    [Fact]
    public void A_cabinet_declaring_only_readings_makes_the_channel_list_read_only()
    {
        var fridge = new DiscoveredApplianceDevice("fridge", "Fridge", null)
        {
            Channels = [new DiscoveredApplianceChannel(0, "Fridge") { Members = [new DiscoveredChannelMember("currentTemperature", "c0", "Current", false)] }],
        };

        DiscoveredDeviceDescriptors.Build(fridge)!.Capabilities.Single(c => c.Key == "appliance.channels").Controllable.Should().BeFalse();
    }

    private static TypedDiscoveredDevice FullyFeatured(string kind, bool c) => kind switch
    {
        "cover" => new DiscoveredCoverDevice("cover", "Cover", null, Numeric(c),
            StateControl: Enum(c), Moving: Toggle(c), TiltAngle: Numeric(c), BatteryLow: Toggle(c),
            TiltPercent: Numeric(c), DeviceClass: Enum(c)),
        "gas" => new DiscoveredGasDetectorDevice("gas", "Gas", null,
            GasDetected: Toggle(c), GasConcentration: Numeric(c), TestMode: Toggle(c), BatteryLevel: Numeric(c),
            BatteryLow: Toggle(c), EndOfLife: Toggle(c), FaultDetected: Toggle(c), Muted: Toggle(c),
            Sensitivity: Enum(c), AlarmState: Enum(c)),
        "valve" => new DiscoveredValveDevice("valve", "Valve", null, Toggle(c),
            State: Enum(c), Position: Numeric(c), BatteryLow: Toggle(c)),
        "siren" => new DiscoveredSirenDevice("siren", "Siren", null, Toggle(c),
            Tone: Enum(c), Volume: Numeric(c), Duration: Numeric(c), Strobe: Toggle(c)),
        "humidifier" => new DiscoveredHumidifierDevice("humidifier", "Humidifier", null, Toggle(c),
            CurrentHumidity: Numeric(c), TargetHumidity: Numeric(c), Mode: Enum(c), DeviceClass: Enum(c), BatteryLow: Toggle(c)),
        "waterheater" => new DiscoveredWaterHeaterDevice("waterheater", "Water heater", null, Toggle(c),
            CurrentTemperature: Numeric(c), TargetTemperature: Numeric(c), Mode: Enum(c), AwayMode: Toggle(c))
        {
            Boost = Toggle(c),
            BoostDuration = Numeric(c),
        },
        "alarmpanel" => new DiscoveredAlarmControlPanelDevice("alarmpanel", "Alarm", null, Enum(c), BatteryLow: Toggle(c)),
        "camera" => new DiscoveredCameraDevice("camera", "Camera", null,
            StreamState: Enum(c), Motion: Toggle(c), MotionDetection: Toggle(c), MotionSensitivity: Numeric(c),
            PrivacyShutter: Toggle(c), LivestreamPrivacy: Toggle(c), RecordingPrivacy: Toggle(c), Recording: Toggle(c),
            SnapshotRecording: Toggle(c), NightVision: Enum(c), NightVisionIllumination: Enum(c), HdrMode: Toggle(c),
            ImageFlipHorizontal: Toggle(c), ImageFlipVertical: Toggle(c), ImageRotation: Numeric(c), FrameRate: Numeric(c),
            Pan: Numeric(c), Tilt: Numeric(c), Zoom: Numeric(c), PtzPreset: Enum(c), PtzMoving: Toggle(c),
            MicrophoneMuted: Toggle(c), MicrophoneVolume: Numeric(c), MicrophoneAgc: Toggle(c), SpeakerMuted: Toggle(c),
            SpeakerVolume: Numeric(c), TwoWayTalk: Enum(c), StatusLight: Toggle(c), StatusLightBrightness: Enum(c),
            ChimeEnabled: Toggle(c), ChimeSound: Enum(c))
        {
            Light = Toggle(c),
            LightBrightness = Numeric(c),
        },
        "light" => new DiscoveredLightDevice("light", "Light", null,
            State: Toggle(c),
            Brightness: Numeric(c),
            ColorTemperature: Numeric(c),
            Color: Color(c),
            Effect: Enum(c),
            Transition: Numeric(c),
            ColorMode: Enum(c))
        {
            EffectSpeed = Numeric(c),
            MusicMode = Toggle(c),
            MusicEffect = Enum(c),
        },
        "switch" => new DiscoveredSwitchDevice("switch", "Switch", null,
            Channels: [new DiscoveredSwitchChannel(0, "One", "s0", c) { SourceId = "ch-0" }],
            Backlight: Toggle(c),
            PowerOnBehavior: Enum(c),
            ChildLock: Enum(c),
            IndicatorMode: Enum(c)),
        "outlet" => new DiscoveredOutletDevice("outlet", "Outlet", null,
            Channels: [new DiscoveredSwitchChannel(0, "One", "s0", c) { SourceId = "ch-0" }],
            PowerWatts: Numeric(c),
            VoltageVolts: Numeric(c),
            CurrentAmperes: Numeric(c),
            EnergyKWh: Numeric(c),
            Backlight: Toggle(c),
            PowerOnBehavior: Enum(c),
            ChildLock: Enum(c),
            IndicatorMode: Enum(c)),
        "sensor" => new DiscoveredSensorDevice("sensor", "Sensor", null,
            Temperature: Numeric(c),
            Humidity: Numeric(c),
            Illuminance: Numeric(c),
            MotionDetected: Toggle(c),
            BatteryLow: Toggle(c),
            BatteryLevel: Numeric(c),
            ContactOpen: Toggle(c),
            Co2: Numeric(c),
            Voc: Numeric(c),
            Pm1: Numeric(c),
            Pm25: Numeric(c),
            Pm10: Numeric(c),
            Formaldehyde: Numeric(c),
            AirQualityIndex: Numeric(c),
            SoilMoisture: Numeric(c),
            Noise: Numeric(c),
            UvIndex: Numeric(c),
            Power: Numeric(c),
            Energy: Numeric(c),
            Voltage: Numeric(c),
            Current: Numeric(c),
            OccupancyDetected: Toggle(c),
            PresenceDetected: Toggle(c),
            LeakDetected: Toggle(c),
            VibrationDetected: Toggle(c),
            TamperDetected: Toggle(c),
            GasDetected: Toggle(c),
            Pressure: Numeric(c),
            LinkQuality: Numeric(c))
        {
            Flow = Numeric(c),
            CarbonMonoxide = Numeric(c),
            NitrogenDioxide = Numeric(c),
            Ozone = Numeric(c),
            Radon = Numeric(c),
            RainDetected = Toggle(c),
            FreezeDetected = Toggle(c),
            EnergyPrice = Numeric(c),
            EnergyPriceCurrency = Text(c),
        },
        "climate" => new DiscoveredClimateDevice("climate", "Climate", null,
            CurrentTemperature: Numeric(c),
            TargetTemperature: Numeric(c),
            Mode: Enum(c),
            RunningState: Enum(c),
            LocalTemperatureCalibration: Numeric(c),
            Preset: Enum(c),
            Position: Numeric(c),
            BatteryLow: Toggle(c),
            WorkdaysSchedule: Text(c),
            HolidaysSchedule: Text(c),
            ChildLock: Enum(c),
            AwayMode: Enum(c),
            AutoLock: Enum(c),
            WindowDetection: Enum(c),
            EcoTemperature: Numeric(c),
            ComfortTemperature: Numeric(c),
            AwayPresetTemperature: Numeric(c),
            BoostTime: Numeric(c),
            AwayPresetDays: Numeric(c),
            Week: Enum(c),
            HeatingSetpoint: Numeric(c),
            CoolingSetpoint: Numeric(c),
            CurrentHumidity: Numeric(c),
            TargetHumidity: Numeric(c),
            FanMode: Enum(c),
            SwingMode: Enum(c),
            SwingHorizontalMode: Enum(c),
            BatteryLevel: Numeric(c)),
        "lock" => new DiscoveredLockDevice("lock", "Lock", null,
            LockState: Enum(c),
            BatteryLevel: Numeric(c),
            BatteryLow: Toggle(c),
            DoorState: Enum(c),
            ChangedBy: Text(c)),
        "fan" => new DiscoveredFanDevice("fan", "Fan", null,
            State: Toggle(c),
            FanMode: Enum(c),
            Oscillating: Toggle(c),
            BatteryLow: Toggle(c),
            SpeedPercent: Numeric(c),
            PresetMode: Enum(c),
            Direction: Enum(c)),
        "smoke" => new DiscoveredSmokeCoDetectorDevice("smoke", "SmokeCoDetector", null,
            Smoke: Toggle(c),
            CarbonMonoxide: Toggle(c),
            CoPpm: Numeric(c),
            TestMode: Toggle(c),
            BatteryLevel: Numeric(c),
            BatteryLow: Toggle(c),
            EndOfLife: Toggle(c),
            FaultDetected: Toggle(c),
            Muted: Toggle(c),
            Sensitivity: Enum(c),
            AlarmState: Enum(c)),
        "vacuum" => new DiscoveredVacuumDevice("vacuum", "Vacuum", null,
            Activity: Enum(c),
            Command: Enum(c),
            FanSpeed: Enum(c),
            BatteryLevel: Numeric(c))
        {
            SelectedAreas = TokenSet(c),
            CurrentArea = Enum(c),
        },
        "chime" => new DiscoveredChimeDevice("chime", "Chime", null, Enum(c),
            Sound: Enum(c), Enabled: Toggle(c)),
        "appliance" => new DiscoveredApplianceDevice("appliance", "Appliance", null,
            DeviceClass: Enum(c),
            OperationalState: Enum(c),
            Command: Enum(c),
            Mode: Enum(c),
            Phase: Text(c),
            RemainingTime: Numeric(c),
            Error: Text(c),
            IsOn: Toggle(c)),
        "airpurifier" => new DiscoveredAirPurifierDevice("airpurifier", "AirPurifier", null,
            State: Toggle(c),
            FanMode: Enum(c),
            Oscillating: Toggle(c),
            SpeedPercent: Numeric(c),
            PresetMode: Enum(c),
            Direction: Enum(c),
            Temperature: Numeric(c),
            Humidity: Numeric(c),
            Co2: Numeric(c),
            Voc: Numeric(c),
            Pm1: Numeric(c),
            Pm25: Numeric(c),
            Pm10: Numeric(c),
            Formaldehyde: Numeric(c),
            AirQualityIndex: Numeric(c),
            AirQuality: Enum(c),
            HepaFilterLife: Numeric(c),
            CarbonFilterLife: Numeric(c),
            HepaFilterChange: Enum(c),
            CarbonFilterChange: Enum(c),
            Command: Enum(c)),
        "mediaplayer" => new DiscoveredMediaPlayerDevice("mediaplayer", "MediaPlayer", null,
            State: Enum(c),
            Volume: Numeric(c),
            IsMuted: Toggle(c),
            Source: Enum(c),
            SoundMode: Enum(c),
            MediaTitle: Text(c),
            MediaArtist: Text(c),
            Command: Enum(c),
            Position: Numeric(c),
            Duration: Numeric(c))
        {
            IsOn = Toggle(c),
        },
        "evcharger" => new DiscoveredEvChargerDevice("evcharger", "EvCharger", null,
            State: Enum(c), ChargingEnabled: Toggle(c), MaximumChargeCurrent: Numeric(c), CircuitCapacity: Numeric(c),
            SessionEnergy: Numeric(c), SessionDuration: Numeric(c), Power: Numeric(c), Energy: Numeric(c),
            Mode: Enum(c), Fault: Text(c), StateOfCharge: Numeric(c)),
        "scenecontroller" => new DiscoveredSceneControllerDevice("scenecontroller", "SceneController", null,
            AvailableEventTypes: [],
            BatteryLevel: Numeric(c),
            BatteryLow: Toggle(c),
            Channels: [new DiscoveredSceneControllerChannel(1, "Button", ["single"]) { SourceId = "b-1" }]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static TypedDiscoveredDevice Bare(string kind, bool c) => kind switch
    {
        "cover" => new DiscoveredCoverDevice("cover", "Cover", null, Numeric(c)),
        "gas" => new DiscoveredGasDetectorDevice("gas", "Gas", null),
        "valve" => new DiscoveredValveDevice("valve", "Valve", null, Toggle(c)),
        "siren" => new DiscoveredSirenDevice("siren", "Siren", null, Toggle(c)),
        "humidifier" => new DiscoveredHumidifierDevice("humidifier", "Humidifier", null, Toggle(c)),
        "waterheater" => new DiscoveredWaterHeaterDevice("waterheater", "Water heater", null, Toggle(c)),
        "alarmpanel" => new DiscoveredAlarmControlPanelDevice("alarmpanel", "Alarm", null, Enum(c)),
        "camera" => new DiscoveredCameraDevice("camera", "Camera", null),
        "light" => new DiscoveredLightDevice("light", "Light", null, State: Toggle(c)),
        "switch" => new DiscoveredSwitchDevice("switch", "Switch", null, Channels: []),
        "outlet" => new DiscoveredOutletDevice("outlet", "Outlet", null, Channels: []),
        "sensor" => new DiscoveredSensorDevice("sensor", "Sensor", null),
        "climate" => new DiscoveredClimateDevice("climate", "Climate", null),
        "lock" => new DiscoveredLockDevice("lock", "Lock", null, LockState: Enum(c)),
        "fan" => new DiscoveredFanDevice("fan", "Fan", null, State: Toggle(c)),
        "smoke" => new DiscoveredSmokeCoDetectorDevice("smoke", "SmokeCoDetector", null),
        "vacuum" => new DiscoveredVacuumDevice("vacuum", "Vacuum", null),
        "chime" => new DiscoveredChimeDevice("chime", "Chime", null, Enum(c)),
        "appliance" => new DiscoveredApplianceDevice("appliance", "Appliance", null),
        "airpurifier" => new DiscoveredAirPurifierDevice("airpurifier", "AirPurifier", null, State: Toggle(c)),
        "mediaplayer" => new DiscoveredMediaPlayerDevice("mediaplayer", "MediaPlayer", null),
        "evcharger" => new DiscoveredEvChargerDevice("evcharger", "EvCharger", null),
        "scenecontroller" => new DiscoveredSceneControllerDevice("scenecontroller", "SceneController", null, AvailableEventTypes: []),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
