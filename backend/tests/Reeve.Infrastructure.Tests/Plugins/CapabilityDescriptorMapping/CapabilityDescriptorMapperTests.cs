using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.CapabilityDescriptorMapping;

public sealed class CapabilityDescriptorMapperTests
{
    private static DiscoveredToggleFeature Toggle(bool controllable = true) => new("state", "State", controllable);
    private static DiscoveredNumericFeature Numeric(bool controllable, double? min = null, double? max = null, string? unit = null, double? step = null) =>
        new("metric", "Metric", controllable, min, max, step, unit);
    private static DiscoveredEnumFeature Enum(bool controllable, params string[] vendorAllowed) =>
        new("mode", "Mode", controllable, vendorAllowed);
    private static DiscoveredColorFeature Color(bool controllable = true) => new("r", "g", "b", "Color", controllable);

    [Fact]
    public void Light_with_brightness_and_color_but_no_color_temperature_omits_colorTemperature_key()
    {
        var light = new DiscoveredLightDevice(
            "light-1", "Lamp", null,
            State: Toggle(controllable: true),
            Brightness: Numeric(controllable: true, min: 0, max: 254 ),
            ColorTemperature: null,
            Color: Color(controllable: true));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.Light);
        descriptor.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            new[] { "light.isOn", "light.brightness", "light.color" },
            "presence is the declaration — colorTemperature is null on the record so it must be absent");
        descriptor.Capabilities.Should().NotContain(c => c.Key == "light.colorTemperature");
    }

    [Fact]
    public void Sensor_declares_only_present_features()
    {
        var sensor = new DiscoveredSensorDevice(
            "sensor-1", "Probe", null,
            Temperature: Numeric(controllable: false),
            Humidity: null,
            Illuminance: null,
            MotionDetected: null,
            BatteryLow: null,
            BatteryLevel: Numeric(controllable: false));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sensor);

        descriptor!.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            new[] { "sensor.temperature", "sensor.batteryLevel" });
    }

    [Fact]
    public void Light_number_entries_take_canonical_unit_from_catalog_regardless_of_vendor_unit()
    {
        var light = new DiscoveredLightDevice(
            "light-2", "Lamp", null,
            State: Toggle(),
            Brightness: Numeric(controllable: true, min: 0, max: 100, unit: "raw254"),
            ColorTemperature: Numeric(controllable: true, min: 2700, max: 6500, unit: "mired"));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        var brightness = descriptor!.Capabilities.Single(c => c.Key == "light.brightness");
        brightness.Kind.Should().Be(CapabilityKind.Number);
        brightness.Unit.Should().Be("percent", "the canonical unit comes from the catalog, not the vendor unit string");

        var colorTemp = descriptor.Capabilities.Single(c => c.Key == "light.colorTemperature");
        colorTemp.Unit.Should().Be("kelvin", "colorTemperature is canonical kelvin, never the vendor mired");
    }

    [Fact]
    public void Outlet_energy_carries_canonical_watt_hour_not_vendor_kWh()
    {
        var outlet = new DiscoveredOutletDevice(
            "outlet-1", "Plug", null,
            Channels: new[] { new DiscoveredSwitchChannel(0, "Plug", "state", IsControllable: true) },
            PowerWatts: Numeric(controllable: false, unit: "W"),
            VoltageVolts: Numeric(controllable: false, unit: "V"),
            CurrentAmperes: Numeric(controllable: false, unit: "A"),
            EnergyKWh: Numeric(controllable: false, unit: "kWh"));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(outlet);

        descriptor!.Capabilities.Single(c => c.Key == "outlet.power.energy").Unit.Should().Be(
            "watt_hour", "the descriptor declares the canonical unit; the value-unit cutover is a separate audit");
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.power").Unit.Should().Be("watt");
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.voltage").Unit.Should().Be("volt");
        descriptor.Capabilities.Single(c => c.Key == "outlet.power.current").Unit.Should().Be("ampere");
    }

    [Fact]
    public void Controllability_is_taken_from_each_feature()
    {
        var climate = new DiscoveredClimateDevice(
            "trv-1", "TRV", null,
            CurrentTemperature: Numeric(controllable: false),
            TargetTemperature: Numeric(controllable: true),
            Mode: Enum(controllable: true, "heat", "off"));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(climate);

        descriptor!.Capabilities.Single(c => c.Key == "climate.currentTemperature").Controllable.Should().BeFalse();
        descriptor.Capabilities.Single(c => c.Key == "climate.targetTemperature").Controllable.Should().BeTrue();
        descriptor.Capabilities.Single(c => c.Key == "climate.mode").Controllable.Should().BeTrue();
    }

    [Fact]
    public void Climate_declares_batteryLevel_only_when_the_feature_is_present()
    {
        var withBattery = new DiscoveredClimateDevice(
            "trv-battery", "TRV", null,
            CurrentTemperature: Numeric(controllable: false),
            BatteryLevel: Numeric(controllable: false));

        var withBatteryDescriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(withBattery);
        var batteryCap = withBatteryDescriptor!.Capabilities.Single(c => c.Key == "climate.batteryLevel");
        batteryCap.Kind.Should().Be(CapabilityKind.Number);
        batteryCap.Controllable.Should().BeFalse();
        batteryCap.Unit.Should().Be("percent", "the canonical unit comes from the catalog");

        var withoutBattery = new DiscoveredClimateDevice(
            "trv-nobattery", "TRV", null,
            CurrentTemperature: Numeric(controllable: false));

        var withoutBatteryDescriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(withoutBattery);
        withoutBatteryDescriptor!.Capabilities.Should().NotContain(c => c.Key == "climate.batteryLevel",
            "BatteryLevel is null on the record so the capability must be absent");
    }

    [Fact]
    public void Switch_channels_controllability_is_true_when_any_channel_is_controllable()
    {
        var sw = new DiscoveredSwitchDevice(
            "sw-1", "Gang", null,
            Channels: new[]
            {
                new DiscoveredSwitchChannel(0, "L1", "state_l1", IsControllable: false),
                new DiscoveredSwitchChannel(1, "L2", "state_l2", IsControllable: true),
            },
            Backlight: Toggle(controllable: true));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sw);

        descriptor!.Capabilities.Single(c => c.Key == "switch.channels").Controllable.Should().BeTrue(
            "the channel-list controllability is the OR of the channels'");
        descriptor.Capabilities.Single(c => c.Key == "switch.channels").Kind.Should().Be(CapabilityKind.Channel);
        descriptor.Capabilities.Single(c => c.Key == "switch.backlight").Controllable.Should().BeTrue();
    }

    [Fact]
    public void Switch_channels_controllability_is_false_when_no_channel_is_controllable()
    {
        var sw = new DiscoveredSwitchDevice(
            "sw-2", "Readonly gang", null,
            Channels: new[] { new DiscoveredSwitchChannel(0, "L1", "state_l1", IsControllable: false) });

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sw);

        descriptor!.Capabilities.Single(c => c.Key == "switch.channels").Controllable.Should().BeFalse();
    }

    [Fact]
    public void Lock_lockState_falls_back_to_full_canonical_set_when_feature_reports_vendor_tokens()
    {
        var lockDev = new DiscoveredLockDevice(
            "lock-1", "Door", null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock", IsControllable: true, new[] { "LOCK", "UNLOCK" }));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(lockDev);

        var lockState = descriptor!.Capabilities.Single(c => c.Key == "lock.lockState");
        lockState.Kind.Should().Be(CapabilityKind.Enum);
        lockState.AllowedTokens.Should().BeEquivalentTo(
            CanonicalCapabilityCatalog.Lock.Single(d => d.Key == "lock.lockState").AllowedTokens,
            "vendor tokens don't intersect the canonical set, so the descriptor tolerantly widens to the full catalog");
        lockState.AllowedTokens.Should().BeEquivalentTo(new[] { "locked", "unlocked", "jammed", "unknown", "locking", "unlocking", "unlatched" });
    }

    [Fact]
    public void Climate_mode_narrows_to_canonical_tokens_the_feature_reports()
    {
        var climate = new DiscoveredClimateDevice(
            "trv-2", "TRV", null,
            Mode: Enum(controllable: true, "heat", "cool"));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(climate);

        descriptor!.Capabilities.Single(c => c.Key == "climate.mode").AllowedTokens.Should().Equal(
            new[] { "heat", "cool" },
            "when the feature reports canonical tokens the descriptor narrows to exactly that subset (catalog order)");
    }

    [Fact]
    public void Climate_mode_falls_back_to_catalog_when_feature_reports_a_non_canonical_token()
    {
        var climate = new DiscoveredClimateDevice(
            "trv-3", "TRV", null,
            Mode: Enum(controllable: true, "heat", "cool_x" ));

        var act = () => InfrastructureDeviceEventSink.BuildCapabilityDescriptor(climate);
        var descriptor = act.Should().NotThrow(
            "a non-canonical token must not break the builder's subset check — the mapper widens instead").Subject;

        descriptor!.Capabilities.Single(c => c.Key == "climate.mode").AllowedTokens.Should().Equal(
            new[] { "heat" },
            "the canonical token survives; the non-canonical one is dropped (partial-canonical narrowing, still no throw)");
    }

    [Fact]
    public void Enum_falls_back_to_full_catalog_when_no_reported_token_is_canonical()
    {
        var climate = new DiscoveredClimateDevice(
            "trv-4", "TRV", null,
            Mode: Enum(controllable: true, "HEAT", "COOL" ));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(climate);

        descriptor!.Capabilities.Single(c => c.Key == "climate.mode").AllowedTokens.Should().BeEquivalentTo(
            CanonicalCapabilityCatalog.Climate.Single(d => d.Key == "climate.mode").AllowedTokens,
            "no reported token intersects the canonical set, so the descriptor falls back to the full catalog");
    }

    [Fact]
    public void Coordinator_yields_no_descriptor()
    {
        var coord = new DiscoveredCoordinatorDevice(
            "coord-1", "Hub", null,
            FirmwareVersion: new DiscoveredTextFeature("fw", "Firmware", IsControllable: false));

        InfrastructureDeviceEventSink.BuildCapabilityDescriptor(coord).Should().BeNull();
    }

    [Fact]
    public void Unknown_device_yields_no_descriptor()
    {
        var unknown = new DiscoveredUnknownDevice("u-1", "Mystery", null);

        InfrastructureDeviceEventSink.BuildCapabilityDescriptor(unknown).Should().BeNull();
    }

    [Fact]
    public void SmokeDetector_declares_canonical_smokeDetected_toggle()
    {
        var smoke = new DiscoveredSmokeCoDetectorDevice(
            "smoke-1", "Hall smoke", null,
            Smoke: Toggle(controllable: false),
            BatteryLevel: Numeric(controllable: false));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(smoke);

        descriptor!.DeviceType.Should().Be(DeviceType.SmokeCoDetector);
        var smokeCap = descriptor.Capabilities.Single(c => c.Key == "smokecodetector.smokeDetected");
        smokeCap.Kind.Should().Be(CapabilityKind.Toggle);
        smokeCap.Controllable.Should().BeFalse();
        descriptor.Capabilities.Should().Contain(c => c.Key == "smokecodetector.batteryLevel");
    }

    [Fact]
    public void Fan_declares_isOn_toggle_and_narrows_fanMode_to_reported_canonical_tokens()
    {
        var fan = new DiscoveredFanDevice(
            "fan-1", "Ceiling fan", null,
            State: Toggle(controllable: true),
            FanMode: Enum(controllable: true, "low", "high"));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(fan);

        descriptor!.Capabilities.Single(c => c.Key == "fan.isOn").Kind.Should().Be(CapabilityKind.Toggle);
        descriptor.Capabilities.Single(c => c.Key == "fan.fanMode").AllowedTokens.Should().Equal(
            new[] { "low", "high" },
            "low/high are canonical tokens, so fanMode narrows to that subset (a fan with only two speeds)");
    }

    [Fact]
    public void Light_effect_carries_the_devices_effect_strings_as_an_OpenEnum_entry()
    {
        var light = new DiscoveredLightDevice(
            "light-fx", "Strip", null,
            State: Toggle(controllable: true),
            Effect: new DiscoveredEnumFeature("effect", "Effect", IsControllable: true, new[] { "rainbow", "pulse" }));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        var effect = descriptor!.Capabilities.Single(c => c.Key == "light.effect");
        effect.Kind.Should().Be(CapabilityKind.OpenEnum, "light.effect is an OpenEnum capability");
        effect.AllowedTokens.Should().Equal(
            new[] { "rainbow", "pulse" },
            "the effect names are device-specific free strings carried verbatim in AllowedTokens");
        effect.Controllable.Should().BeTrue();
    }

    [Fact]
    public void Light_without_effect_omits_the_light_effect_entry()
    {
        var light = new DiscoveredLightDevice(
            "light-noeffect", "Bulb", null,
            State: Toggle(controllable: true),
            Brightness: Numeric(controllable: true));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        descriptor!.Capabilities.Should().NotContain(c => c.Key == "light.effect",
            "a light with no effect feature declares no light.effect entry (presence is inclusion)");
    }

    [Fact]
    public void Light_effect_speed_is_advertised_when_the_plugin_declares_it()
    {
        var light = new DiscoveredLightDevice("light-3", "Strip", null, State: Toggle())
        {
            EffectSpeed = Numeric(controllable: true, min: 0, max: 100, unit: "percent", step: 1),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        var speed = descriptor!.Capabilities.Single(c => c.Key == "light.effectSpeed");
        speed.Kind.Should().Be(CapabilityKind.Number);
        speed.Controllable.Should().BeTrue();
        speed.Min.Should().Be(0);
        speed.Max.Should().Be(100);
        speed.Step.Should().Be(1);
    }

    [Fact]
    public void Light_music_mode_and_effect_are_advertised_when_the_plugin_declares_them()
    {
        var light = new DiscoveredLightDevice("light-5", "Strip", null, State: Toggle())
        {
            MusicMode = Toggle(controllable: true),
            MusicEffect = Enum(controllable: true, "pulse", "sparkle"),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        var mode = descriptor!.Capabilities.Single(c => c.Key == "light.musicMode");
        mode.Kind.Should().Be(CapabilityKind.Toggle);
        mode.Controllable.Should().BeTrue();
        var effect = descriptor.Capabilities.Single(c => c.Key == "light.musicEffect");
        effect.Kind.Should().Be(CapabilityKind.OpenEnum);
        effect.AllowedTokens.Should().Equal("pulse", "sparkle");
    }

    [Fact]
    public void Light_without_a_music_mode_does_not_advertise_one()
    {
        var light = new DiscoveredLightDevice("light-6", "Lamp", null, State: Toggle());

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        descriptor!.Capabilities.Should().NotContain(c => c.Key == "light.musicMode" || c.Key == "light.musicEffect",
            "presence is inclusion");
    }

    [Fact]
    public void Light_without_effect_speed_does_not_advertise_it()
    {
        var light = new DiscoveredLightDevice("light-4", "Lamp", null, State: Toggle());

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light);

        descriptor!.Capabilities.Should().NotContain(c => c.Key == "light.effectSpeed",
            "presence is inclusion");
    }

    [Fact]
    public void Switch_channels_carry_stable_declarations_from_channel_names()
    {
        var sw = new DiscoveredSwitchDevice(
            "sw-2gang", "Wall switch", null,
            Channels: new[]
            {
                new DiscoveredSwitchChannel(0, "Left", "state_l", IsControllable: true) { SourceId = "left" },
                new DiscoveredSwitchChannel(1, "Right", "state_r", IsControllable: true) { SourceId = "right" },
            });

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sw);

        var channels = descriptor!.Capabilities.Single(c => c.Key == "switch.channels");
        channels.Kind.Should().Be(CapabilityKind.Channel);
        channels.Channels.Should().Equal(
            new ChannelDeclaration(0, "left", "Left", true),
            new ChannelDeclaration(1, "right", "Right", true));
    }

    [Fact]
    public void SceneController_with_battery_and_buttons_declares_battery_and_channel_capabilities()
    {
        var scene = new DiscoveredSceneControllerDevice(
            "scene-1", "Remote", null,
            AvailableEventTypes: new[] { "sceneController.scene" },
            BatteryLevel: Numeric(controllable: false, min: 0, max: 100, unit: "raw254" ),
            BatteryLow: Toggle(controllable: false),
            Channels: new[]
            {
                new DiscoveredSceneControllerChannel(0, "Button 1", new[] { "single" }),
                new DiscoveredSceneControllerChannel(1, "Button 2", new[] { "single", "hold" }),
            });

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(scene);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.SceneController);
        descriptor.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            new[] { "scenecontroller.batteryLevel", "scenecontroller.batteryLow", "scenecontroller.channels" });

        var batteryLevel = descriptor.Capabilities.Single(c => c.Key == "scenecontroller.batteryLevel");
        batteryLevel.Kind.Should().Be(CapabilityKind.Number);
        batteryLevel.Controllable.Should().BeFalse("battery telemetry is read-only");
        batteryLevel.Unit.Should().Be("percent", "the canonical unit comes from the catalog, not the vendor unit string");
        batteryLevel.Min.Should().Be(0d, "the feature's MinValue is forwarded");
        batteryLevel.Max.Should().Be(100d, "the feature's MaxValue is forwarded");

        var batteryLow = descriptor.Capabilities.Single(c => c.Key == "scenecontroller.batteryLow");
        batteryLow.Kind.Should().Be(CapabilityKind.Toggle);
        batteryLow.Controllable.Should().BeFalse();

        var channels = descriptor.Capabilities.Single(c => c.Key == "scenecontroller.channels");
        channels.Kind.Should().Be(CapabilityKind.Channel);
        channels.Controllable.Should().BeFalse("buttons are stateless — never controllable");
        channels.Channels.Should().Equal(
            new ChannelDeclaration(0, null, "Button 1", false),
            new ChannelDeclaration(1, null, "Button 2", false));
    }

    [Fact]
    public void SceneController_declares_only_present_features()
    {
        var scene = new DiscoveredSceneControllerDevice(
            "scene-2", "Low-battery-only remote", null,
            AvailableEventTypes: new[] { "sceneController.scene" },
            BatteryLow: Toggle(controllable: false));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(scene);

        descriptor!.Capabilities.Select(c => c.Key).Should().BeEquivalentTo(
            new[] { "scenecontroller.batteryLow" },
            "only the non-null features appear — no battery level, no channels");
    }

    [Fact]
    public void SceneController_without_battery_or_buttons_declares_no_capabilities()
    {
        var scene = new DiscoveredSceneControllerDevice(
            "scene-3", "Basic remote", null,
            AvailableEventTypes: new[] { "sceneController.scene" });

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(scene);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.SceneController);
        descriptor.Capabilities.Should().BeEmpty(
            "no battery and no buttons are present, so no capability is declared");
    }

    [Fact]
    public void Numeric_feature_min_max_step_are_forwarded_into_the_number_entry()
    {
        var sensor = new DiscoveredSensorDevice(
            "sensor-range", "Probe", null,
            Temperature: new DiscoveredNumericFeature("temp", "Temp", IsControllable: false, MinValue: -10d, MaxValue: 40d, Step: 0.5d));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sensor);

        var temperature = descriptor!.Capabilities.Single(c => c.Key == "sensor.temperature");
        temperature.Min.Should().Be(-10d);
        temperature.Max.Should().Be(40d);
        temperature.Step.Should().Be(0.5d);
        temperature.Unit.Should().Be("celsius", "the canonical unit still comes from the catalog");
    }

    [Fact]
    public void Numeric_feature_with_null_ranges_forwards_null()
    {
        var sensor = new DiscoveredSensorDevice(
            "sensor-norange", "Probe", null,
            Temperature: Numeric(controllable: false ));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sensor);

        var temperature = descriptor!.Capabilities.Single(c => c.Key == "sensor.temperature");
        temperature.Min.Should().BeNull("a feature with no range passes null; the catalog type-level range is the floor");
        temperature.Max.Should().BeNull();
        temperature.Step.Should().BeNull();
    }

    [Theory]
    [InlineData("sensor.co2",             "Co2")]
    [InlineData("sensor.voc",             "Voc")]
    [InlineData("sensor.pm1",             "Pm1")]
    [InlineData("sensor.pm25",            "Pm25")]
    [InlineData("sensor.pm10",            "Pm10")]
    [InlineData("sensor.formaldehyde",    "Formaldehyde")]
    [InlineData("sensor.airQualityIndex", "AirQualityIndex")]
    [InlineData("sensor.soilMoisture",    "SoilMoisture")]
    [InlineData("sensor.noise",           "Noise")]
    [InlineData("sensor.uvIndex",         "UvIndex")]
    [InlineData("sensor.power",           "Power")]
    [InlineData("sensor.energy",          "Energy")]
    [InlineData("sensor.voltage",         "Voltage")]
    [InlineData("sensor.current",         "Current")]
    [InlineData("sensor.flow",            "Flow")]
    [InlineData("sensor.carbonMonoxide",  "CarbonMonoxide")]
    [InlineData("sensor.nitrogenDioxide", "NitrogenDioxide")]
    [InlineData("sensor.ozone",           "Ozone")]
    [InlineData("sensor.radon",           "Radon")]
    public void DescriptorBuilder_SlotPresent_EmitsNumberEntryWithForwardedRange(
        string expectedKey, string slotName)
    {
        var feature = new DiscoveredNumericFeature("src", "Label", IsControllable: false,
            MinValue: 0d, MaxValue: 100d, Step: 0.5d);
        var sensor = BuildDiscoveredSensorWithSlot(slotName, feature);

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sensor);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.Sensor);

        descriptor.Capabilities.Should().Contain(c => c.Key == expectedKey,
            $"slot {slotName} is non-null so descriptor must include {expectedKey}");

        var cap = descriptor.Capabilities.Single(c => c.Key == expectedKey);
        cap.Kind.Should().Be(CapabilityKind.Number, $"{expectedKey} is a numeric capability");
        cap.Min.Should().Be(0d, $"{expectedKey}: feature MinValue must be forwarded");
        cap.Max.Should().Be(100d, $"{expectedKey}: feature MaxValue must be forwarded");
        cap.Step.Should().Be(0.5d, $"{expectedKey}: feature Step must be forwarded");
    }

    private static DiscoveredSensorDevice BuildDiscoveredSensorWithSlot(
        string slotName, DiscoveredNumericFeature feature) =>
        slotName switch
        {
            "Co2"             => new DiscoveredSensorDevice("s", "S", null, Co2: feature),
            "Voc"             => new DiscoveredSensorDevice("s", "S", null, Voc: feature),
            "Pm1"             => new DiscoveredSensorDevice("s", "S", null, Pm1: feature),
            "Pm25"            => new DiscoveredSensorDevice("s", "S", null, Pm25: feature),
            "Pm10"            => new DiscoveredSensorDevice("s", "S", null, Pm10: feature),
            "Formaldehyde"    => new DiscoveredSensorDevice("s", "S", null, Formaldehyde: feature),
            "AirQualityIndex" => new DiscoveredSensorDevice("s", "S", null, AirQualityIndex: feature),
            "SoilMoisture"    => new DiscoveredSensorDevice("s", "S", null, SoilMoisture: feature),
            "Noise"           => new DiscoveredSensorDevice("s", "S", null, Noise: feature),
            "UvIndex"         => new DiscoveredSensorDevice("s", "S", null, UvIndex: feature),
            "Power"           => new DiscoveredSensorDevice("s", "S", null, Power: feature),
            "Energy"          => new DiscoveredSensorDevice("s", "S", null, Energy: feature),
            "Voltage"         => new DiscoveredSensorDevice("s", "S", null, Voltage: feature),
            "Current"         => new DiscoveredSensorDevice("s", "S", null, Current: feature),
            "Flow"            => new DiscoveredSensorDevice("s", "S", null) { Flow = feature },
            "CarbonMonoxide"  => new DiscoveredSensorDevice("s", "S", null) { CarbonMonoxide = feature },
            "NitrogenDioxide" => new DiscoveredSensorDevice("s", "S", null) { NitrogenDioxide = feature },
            "Ozone"           => new DiscoveredSensorDevice("s", "S", null) { Ozone = feature },
            "Radon"           => new DiscoveredSensorDevice("s", "S", null) { Radon = feature },
            _ => throw new ArgumentOutOfRangeException(nameof(slotName), slotName, "Unknown slot")
        };

    [Theory]
    [InlineData("sensor.occupancyDetected", "OccupancyDetected")]
    [InlineData("sensor.presenceDetected",  "PresenceDetected")]
    [InlineData("sensor.leakDetected",      "LeakDetected")]
    [InlineData("sensor.vibrationDetected", "VibrationDetected")]
    [InlineData("sensor.tamperDetected",    "TamperDetected")]
    [InlineData("sensor.gasDetected",       "GasDetected")]
    public void DescriptorBuilder_SlotPresent_EmitsToggleEntry(
        string expectedKey, string slotName)
    {
        var feature = Toggle(controllable: false);
        var sensor = BuildDiscoveredSensorWithToggleSlot(slotName, feature);

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(sensor);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.Sensor);

        descriptor.Capabilities.Should().Contain(c => c.Key == expectedKey,
            $"slot {slotName} is non-null so descriptor must include {expectedKey}");

        var cap = descriptor.Capabilities.Single(c => c.Key == expectedKey);
        cap.Kind.Should().Be(CapabilityKind.Toggle, $"{expectedKey} is a binary capability → Toggle");
        cap.Controllable.Should().BeFalse($"{expectedKey}: feature.IsControllable=false must be forwarded");
    }

    private static DiscoveredSensorDevice BuildDiscoveredSensorWithToggleSlot(
        string slotName, DiscoveredToggleFeature feature) =>
        slotName switch
        {
            "OccupancyDetected" => new DiscoveredSensorDevice("s", "S", null, OccupancyDetected: feature),
            "PresenceDetected"  => new DiscoveredSensorDevice("s", "S", null, PresenceDetected:  feature),
            "LeakDetected"      => new DiscoveredSensorDevice("s", "S", null, LeakDetected:      feature),
            "VibrationDetected" => new DiscoveredSensorDevice("s", "S", null, VibrationDetected: feature),
            "TamperDetected"    => new DiscoveredSensorDevice("s", "S", null, TamperDetected:    feature),
            "GasDetected"       => new DiscoveredSensorDevice("s", "S", null, GasDetected:       feature),
            _ => throw new ArgumentOutOfRangeException(nameof(slotName), slotName, "Unknown toggle slot")
        };

    [Theory]
    [InlineData("smokecodetector.endOfLife",    "EndOfLife", false)]
    [InlineData("smokecodetector.faultDetected", "FaultDetected", false)]
    [InlineData("smokecodetector.muted",         "Muted", false)]
    [InlineData("smokecodetector.endOfLife",    "EndOfLife", true)]
    [InlineData("smokecodetector.faultDetected", "FaultDetected", true)]
    [InlineData("smokecodetector.muted",         "Muted", true)]
    public void ToggleSlotPresent_EmitsToggleEntry(string expectedKey, string slotName, bool carbonMonoxideBase)
    {
        var feature = Toggle(controllable: false);
        var detector = BuildDiscoveredDetectorWithToggleSlot(slotName, feature, carbonMonoxideBase);

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(detector);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.SmokeCoDetector);
        descriptor.Capabilities.Should().Contain(c => c.Key == expectedKey,
            $"slot {slotName} is non-null so descriptor must include {expectedKey}");

        var cap = descriptor.Capabilities.Single(c => c.Key == expectedKey);
        cap.Kind.Should().Be(CapabilityKind.Toggle, $"{expectedKey} is a toggle capability");
        cap.Controllable.Should().BeFalse($"{expectedKey}: feature.IsControllable=false must be forwarded");
    }

    [Theory]
    [InlineData("smokecodetector.sensitivity", new[] { "low", "standard", "high" }, false)]
    [InlineData("smokecodetector.alarmState",  new[] { "normal", "warning", "critical" }, false)]
    [InlineData("smokecodetector.sensitivity", new[] { "low", "standard", "high" }, true)]
    [InlineData("smokecodetector.alarmState",  new[] { "normal", "warning", "critical" }, true)]
    public void EnumSlotPresent_EmitsEnumEntryWithCorrectTokens(
        string expectedKey, string[] expectedTokens, bool carbonMonoxideBase)
    {
        var baseToggle = Toggle(controllable: false);
        var detector = (expectedKey == "smokecodetector.sensitivity", carbonMonoxideBase) switch
        {
            (true, false) => new DiscoveredSmokeCoDetectorDevice("sd-1", "Hall detector", null,
                Smoke: baseToggle, Sensitivity: Enum(controllable: false, "low", "standard", "high")),
            (false, false) => new DiscoveredSmokeCoDetectorDevice("sd-1", "Hall detector", null,
                Smoke: baseToggle, AlarmState: Enum(controllable: false, "normal", "warning", "critical")),
            (true, true) => new DiscoveredSmokeCoDetectorDevice("sd-1", "Hall detector", null,
                CarbonMonoxide: baseToggle, Sensitivity: Enum(controllable: false, "low", "standard", "high")),
            (false, true) => new DiscoveredSmokeCoDetectorDevice("sd-1", "Hall detector", null,
                CarbonMonoxide: baseToggle, AlarmState: Enum(controllable: false, "normal", "warning", "critical")),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(detector);

        descriptor.Should().NotBeNull();
        descriptor!.Capabilities.Should().Contain(c => c.Key == expectedKey,
            $"enum slot is non-null so descriptor must include {expectedKey}");

        var cap = descriptor.Capabilities.Single(c => c.Key == expectedKey);
        cap.Kind.Should().Be(CapabilityKind.Enum, $"{expectedKey} is an enum capability");
        cap.AllowedTokens.Should().BeEquivalentTo(expectedTokens,
            $"{expectedKey} AllowedTokens must equal the canonical token set");
    }

    [Fact]
    public void Smoke_AllNewSlotsAbsent_EmitsNoneOfTheFiveKeys()
    {
        var smoke = new DiscoveredSmokeCoDetectorDevice(
            "sd-absent", "Absent smoke", null,
            Smoke: Toggle(controllable: false));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(smoke);

        var b3SmokeKeys = new[]
        {
            "smokecodetector.endOfLife", "smokecodetector.faultDetected", "smokecodetector.muted",
            "smokecodetector.sensitivity", "smokecodetector.alarmState"
        };
        foreach (var key in b3SmokeKeys)
        {
            descriptor!.Capabilities.Should().NotContain(c => c.Key == key,
                $"slot for {key} is null so the descriptor must not list that key");
        }
    }

    [Fact]
    public void SmokeDetector_Muted_Controllable_WhenSourceDeclaresControllable()
    {
        var smoke = new DiscoveredSmokeCoDetectorDevice("sd-muted", "Hall smoke", null,
            Smoke: Toggle(controllable: false),
            Muted: Toggle(controllable: true ));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(smoke);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.SmokeCoDetector);
        var mutedCap = descriptor.Capabilities.Single(c => c.Key == "smokecodetector.muted");
        mutedCap.Kind.Should().Be(CapabilityKind.Toggle, "muted is a Toggle capability");
        mutedCap.Controllable.Should().BeTrue(
            "Muted.IsControllable=true must be forwarded to the descriptor Controllable=true");
    }

    [Fact]
    public void CombinedDevice_Descriptor_ListsBothSmokeDetectedAndCoDetectedKeys()
    {
        var combined = new DiscoveredSmokeCoDetectorDevice("sd-combo", "Combo Alarm", null,
            Smoke: Toggle(controllable: false),
            CarbonMonoxide: Toggle(controllable: false));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(combined);

        descriptor.Should().NotBeNull();
        descriptor!.DeviceType.Should().Be(DeviceType.SmokeCoDetector, "unified type regardless of which slots are set");
        descriptor.Capabilities.Should().Contain(c => c.Key == "smokecodetector.smokeDetected",
            "Smoke slot is non-null → smokecodetector.smokeDetected must appear");
        descriptor.Capabilities.Should().Contain(c => c.Key == "smokecodetector.coDetected",
            "CarbonMonoxide slot is non-null → smokecodetector.coDetected must appear");
    }

    [Fact]
    public void HAP_E_Lock_doorState_declared_read_only_in_descriptor()
    {
        var lockDev = new DiscoveredLockDevice(
            "lock-2", "Door", null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true, new[] { "LOCK", "UNLOCK" }),
            DoorState: new DiscoveredEnumFeature("door_state", "Door State", IsControllable: false, new[] { "open", "closed" }));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(lockDev);

        var doorState = descriptor!.Capabilities.Single(c => c.Key == "lock.doorState");
        doorState.Kind.Should().Be(CapabilityKind.Enum, "door state is a closed enum capability");
        doorState.Controllable.Should().BeFalse("lock.doorState is always read-only (separate door-position sensor)");
        doorState.AllowedTokens.Should().Contain(DoorStateTokens.Open, "catalog set includes 'open'");
        doorState.AllowedTokens.Should().Contain(DoorStateTokens.Closed, "catalog set includes 'closed'");
    }

    [Fact]
    public void HAP_E_Lock_changedBy_declared_read_only_Text_in_descriptor()
    {
        var lockDev = new DiscoveredLockDevice(
            "lock-3", "Door", null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true, new[] { "LOCK", "UNLOCK" }),
            ChangedBy: new DiscoveredTextFeature("action_user", "Changed By", IsControllable: false));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(lockDev);

        var changedBy = descriptor!.Capabilities.Single(c => c.Key == "lock.changedBy");
        changedBy.Kind.Should().Be(CapabilityKind.Text, "changedBy is free-string Text, not Enum");
        changedBy.Controllable.Should().BeFalse("lock.changedBy is always read-only");
    }

    [Fact]
    public void HAP_E_Lock_doorState_and_changedBy_absent_when_not_discovered()
    {
        var lockDev = new DiscoveredLockDevice(
            "lock-4", "Door", null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true, new[] { "LOCK", "UNLOCK" }));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(lockDev);

        descriptor!.Capabilities.Should().NotContain(c => c.Key == "lock.doorState",
            "doorState is absent when the device did not discover a door-position sensor");
        descriptor.Capabilities.Should().NotContain(c => c.Key == "lock.changedBy",
            "changedBy is absent when the device did not discover an action_user expose");
    }

    private static DiscoveredSmokeCoDetectorDevice BuildDiscoveredDetectorWithToggleSlot(
        string slotName, DiscoveredToggleFeature feature, bool carbonMonoxideBase)
    {
        var smoke = carbonMonoxideBase ? null : Toggle(false);
        var co = carbonMonoxideBase ? Toggle(false) : null;
        return slotName switch
        {
            "EndOfLife"     => new DiscoveredSmokeCoDetectorDevice("sd", "SD", null, Smoke: smoke, CarbonMonoxide: co, EndOfLife:     feature),
            "FaultDetected" => new DiscoveredSmokeCoDetectorDevice("sd", "SD", null, Smoke: smoke, CarbonMonoxide: co, FaultDetected: feature),
            "Muted"         => new DiscoveredSmokeCoDetectorDevice("sd", "SD", null, Smoke: smoke, CarbonMonoxide: co, Muted:         feature),
            _ => throw new ArgumentOutOfRangeException(nameof(slotName), slotName, "Unknown detector toggle slot")
        };
    }
}
