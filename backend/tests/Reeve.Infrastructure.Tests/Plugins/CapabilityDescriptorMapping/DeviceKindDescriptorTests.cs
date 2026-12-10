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
            CurrentTemperature: Numeric(c), TargetTemperature: Numeric(c), Mode: Enum(c), AwayMode: Toggle(c)),
        "alarmpanel" => new DiscoveredAlarmControlPanelDevice("alarmpanel", "Alarm", null, Enum(c), BatteryLow: Toggle(c)),
        "camera" => new DiscoveredCameraDevice("camera", "Camera", null,
            StreamState: Enum(c), Motion: Toggle(c), MotionDetection: Toggle(c), MotionSensitivity: Numeric(c),
            PrivacyShutter: Toggle(c), LivestreamPrivacy: Toggle(c), RecordingPrivacy: Toggle(c), Recording: Toggle(c),
            SnapshotRecording: Toggle(c), NightVision: Enum(c), NightVisionIllumination: Enum(c), HdrMode: Toggle(c),
            ImageFlipHorizontal: Toggle(c), ImageFlipVertical: Toggle(c), ImageRotation: Numeric(c), FrameRate: Numeric(c),
            Pan: Numeric(c), Tilt: Numeric(c), Zoom: Numeric(c), PtzPreset: Enum(c), PtzMoving: Toggle(c),
            MicrophoneMuted: Toggle(c), MicrophoneVolume: Numeric(c), MicrophoneAgc: Toggle(c), SpeakerMuted: Toggle(c),
            SpeakerVolume: Numeric(c), TwoWayTalk: Enum(c), StatusLight: Toggle(c), StatusLightBrightness: Enum(c),
            ChimeEnabled: Toggle(c), ChimeSound: Enum(c)),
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
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
