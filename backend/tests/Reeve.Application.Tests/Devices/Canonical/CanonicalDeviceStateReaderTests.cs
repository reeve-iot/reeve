using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Entities;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public class CanonicalDeviceStateReaderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-03T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public void Reads_sensor_number_and_toggle_capabilities_by_canonical_key()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-src", "Bedroom", Online: true, LastUpdateUtc: Now,
            Temperature: 21.5, Humidity: 47.5, MotionDetected: true, BatteryLevel: 88);

        var device = BuildDevice("Sensor", sensor);
        var state = CanonicalDeviceStateReader.Read(device);

        state.Should().NotBeNull();

        state!.TryGetNumber("sensor.temperature", out var temp).Should().BeTrue();
        temp.Should().Be(21.5);

        state.TryGetNumber("sensor.humidity", out var humidity).Should().BeTrue();
        humidity.Should().Be(47.5);

        state.TryGetNumber("sensor.batteryLevel", out var battery).Should().BeTrue();
        battery.Should().Be(88);

        state.TryGetToggle("sensor.motionDetected", out var motion).Should().BeTrue();
        motion.Should().BeTrue();
    }

    [Fact]
    public void Reads_enum_capability_as_its_canonical_token()
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-src", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: CanonicalContracts.LockStateTokens.Jammed,
            BatteryLevel: 55);

        var device = BuildDevice("Lock", lockDevice);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("lock.lockState", out var token).Should().BeTrue();
        token.Should().Be("jammed");

        state.TryGetNumber("lock.batteryLevel", out var battery).Should().BeTrue();
        battery.Should().Be(55);
    }

    [Fact]
    public void HAP_E_Lock_doorState_resolves_as_canonical_enum_token()
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-src", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: CanonicalContracts.LockStateTokens.Locked,
            DoorState: CanonicalContracts.DoorStateTokens.Ajar);

        var device = BuildDevice("Lock", lockDevice);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("lock.doorState", out var ds).Should().BeTrue("door state was provided");
        ds.Should().Be("ajar", "canonical DoorStateTokens.Ajar resolves to the string token");
    }

    [Fact]
    public void HAP_E_Lock_doorState_is_null_when_not_provided()
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-src", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: CanonicalContracts.LockStateTokens.Locked);

        var device = BuildDevice("Lock", lockDevice);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("lock.doorState", out _).Should().BeFalse("DoorState was null — capability is absent");
        state.TryGetText("lock.changedBy", out _).Should().BeFalse("ChangedBy was null — capability is absent");
    }

    [Fact]
    public void HAP_E_Lock_changedBy_resolves_as_text()
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-src", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: CanonicalContracts.LockStateTokens.Unlocked,
            ChangedBy: "Alice");

        var device = BuildDevice("Lock", lockDevice);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetText("lock.changedBy", out var changedBy).Should().BeTrue("changed-by was provided");
        changedBy.Should().Be("Alice");
    }

    [Theory]
    [InlineData("locking")]
    [InlineData("unlocking")]
    [InlineData("unlatched")]
    public void HAP_E_LockState_new_tokens_resolve_as_enum(string token)
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-src", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: token);

        var device = BuildDevice("Lock", lockDevice);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("lock.lockState", out var resolved).Should().BeTrue($"lock state {token} must resolve");
        resolved.Should().Be(token);
    }

    [Fact]
    public void Reads_text_capability_verbatim()
    {
        var coordinator = new CanonicalContracts.CoordinatorDevice(
            Guid.NewGuid(), "coord-src", "Hub", Online: true, LastUpdateUtc: Now,
            FirmwareVersion: "1.2.3-beta", NetworkChannel: "15", PairedDeviceCount: 7);

        var device = BuildDevice("Coordinator", coordinator);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetText("coordinator.firmwareVersion", out var fw).Should().BeTrue();
        fw.Should().Be("1.2.3-beta");

        state.TryGetText("coordinator.networkChannel", out var channel).Should().BeTrue();
        channel.Should().Be("15");

        state.TryGetNumber("coordinator.pairedDeviceCount", out var count).Should().BeTrue();
        count.Should().Be(7);
    }

    [Fact]
    public void Light_capabilities_round_trip_through_the_sink_serialisation()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: true, Brightness: 80, ColorTemperature: 3000, Color: null, Effect: "colorloop");

        var device = BuildDevice("Light", light);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetToggle("light.isOn", out var isOn).Should().BeTrue();
        isOn.Should().BeTrue();

        state.TryGetNumber("light.brightness", out var brightness).Should().BeTrue();
        brightness.Should().Be(80);

        state.TryGetNumber("light.colorTemperature", out var ct).Should().BeTrue();
        ct.Should().Be(3000);

        state.TryGetOpenEnum("light.effect", out var effect).Should().BeTrue();
        effect.Should().Be("colorloop");
    }

    [Fact]
    public void Resolves_multi_gang_switch_channels_positionally()
    {
        var sw = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-src", "Wall switch", Online: true, LastUpdateUtc: Now,
            Channels: new[]
            {
                new CanonicalContracts.SwitchChannel(0, IsOn: true, Label: "Left"),
                new CanonicalContracts.SwitchChannel(1, IsOn: false, Label: "Right"),
            },
            Backlight: true,
            PowerOnBehavior: CanonicalContracts.PowerOnBehaviorTokens.Previous);

        var device = BuildDevice("Switch", sw);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetToggle("switch.channels[0].isOn", out var gang0).Should().BeTrue();
        gang0.Should().BeTrue();

        state.TryGetToggle("switch.channels[1].isOn", out var gang1).Should().BeTrue();
        gang1.Should().BeFalse();

        state.TryGetToggle("switch.channels[2].isOn", out _).Should().BeFalse();

        state.TryGetToggle("switch.backlight", out var backlight).Should().BeTrue();
        backlight.Should().BeTrue();

        state.TryGetEnum("switch.powerOnBehavior", out var pob).Should().BeTrue();
        pob.Should().Be("previous");
    }

    [Fact]
    public void State_channel_values_do_not_resolve_without_a_channel_declaration()
    {
        var state = CanonicalDeviceStateReader.From(new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-src", "Wall switch", Online: true, LastUpdateUtc: Now,
            Channels: [new CanonicalContracts.SwitchChannel(7, IsOn: true)]));

        state.TryGetToggle("switch.channels[7].isOn", out _).Should().BeFalse();
    }

    [Fact]
    public void Null_typed_state_reports_no_state_without_throwing()
    {
        var source = CreateSource("ext-deferred", "Cover");
        var device = new LogicalDevice(Guid.NewGuid(), "Cover", "Blind", roomId: null, source, Now);
        AttachState(source, rawJson: "{\"position\":50}", typedStateJson: null);

        CanonicalDeviceStateReader.Read(device).Should().BeNull();

        var act = () => CanonicalDeviceStateReader.TryRead(device, out _);
        act.Should().NotThrow();
        CanonicalDeviceStateReader.TryRead(device, out var state).Should().BeFalse();
        state.Should().BeNull();
    }

    [Fact]
    public void No_current_state_at_all_reports_no_state()
    {
        var source = CreateSource("ext-1", "Sensor");
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Bedroom", roomId: null, source, Now);

        CanonicalDeviceStateReader.Read(device).Should().BeNull();
        CanonicalDeviceStateReader.TryRead(device, out _).Should().BeFalse();
    }

    [Fact]
    public void Honors_the_active_source_projection_on_failover()
    {
        var primary = CreateSource("primary", "Sensor");
        var secondary = CreateSource("secondary", "Sensor");
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Bedroom", roomId: null, primary, Now);
        device.AttachSource(secondary, Now);

        AttachState(primary, "{\"temperature\":20}", SerializeLikeSink(
            new CanonicalContracts.SensorDevice(Guid.NewGuid(), "primary", "Bedroom", true, Now, Temperature: 20)));
        AttachState(secondary, "{\"temperature\":30}", SerializeLikeSink(
            new CanonicalContracts.SensorDevice(Guid.NewGuid(), "secondary", "Bedroom", true, Now, Temperature: 30)));

        device.ActiveSourceId.Should().Be(primary.Id);
        var state = CanonicalDeviceStateReader.Read(device)!;
        state.TryGetNumber("sensor.temperature", out var active).Should().BeTrue();
        active.Should().Be(20);

        device.RecordSourceHealth(primary.Id, SourceHealth.Offline, Now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(secondary.Id);
        var afterFailover = CanonicalDeviceStateReader.Read(device)!;
        afterFailover.TryGetNumber("sensor.temperature", out var failedOver).Should().BeTrue();
        failedOver.Should().Be(30);
    }

    [Fact]
    public void Unknown_capability_key_is_a_clean_miss()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-src", "Bedroom", true, Now, Temperature: 21.5);
        var device = BuildDevice("Sensor", sensor);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("sensor.thisDoesNotExist", out _).Should().BeFalse();
        state.TryGetToggle("light.isOn", out _).Should().BeFalse();
        state.TryGetValue("totally.bogus", out _).Should().BeFalse();
        state.GetKind("sensor.thisDoesNotExist").Should().BeNull();
    }

    [Fact]
    public void Absent_optional_capability_is_a_miss_even_though_the_key_is_valid_for_the_type()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-src", "Bedroom", true, Now, Temperature: 21.5, Humidity: null);
        var device = BuildDevice("Sensor", sensor);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("sensor.humidity", out _).Should().BeFalse();
        state.GetKind("sensor.humidity").Should().Be(CanonicalContracts.CapabilityKind.Number);
    }

    [Fact]
    public void Typed_accessor_misses_on_kind_mismatch()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-src", "Bedroom", true, Now, Temperature: 21.5, MotionDetected: true);
        var device = BuildDevice("Sensor", sensor);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetToggle("sensor.temperature", out _).Should().BeFalse();
        state.TryGetEnum("sensor.temperature", out _).Should().BeFalse();
        state.TryGetText("sensor.temperature", out _).Should().BeFalse();

        state.TryGetNumber("sensor.motionDetected", out _).Should().BeFalse();
    }

    [Fact]
    public void TryGetValue_returns_kind_tagged_value_and_canonical_string()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "Living room", true, Now,
            CurrentTemperature: 19.5,
            Mode: CanonicalContracts.ClimateModeTokens.Heat,
            BatteryLow: true);
        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetValue("climate.currentTemperature", out var temp).Should().BeTrue();
        temp.Kind.Should().Be(CanonicalContracts.CapabilityKind.Number);
        temp.Number.Should().Be(19.5);
        temp.ToCanonicalString().Should().Be("19.5");

        state.TryGetValue("climate.mode", out var mode).Should().BeTrue();
        mode.Kind.Should().Be(CanonicalContracts.CapabilityKind.Enum);
        mode.Text.Should().Be("heat");
        mode.ToCanonicalString().Should().Be("heat");

        state.TryGetValue("climate.batteryLow", out var battery).Should().BeTrue();
        battery.Kind.Should().Be(CanonicalContracts.CapabilityKind.Toggle);
        battery.Boolean.Should().BeTrue();
        battery.ToCanonicalString().Should().Be("true");
    }

    [Fact]
    public void Climate_batteryLevel_set_resolves_via_TryGetNumber()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "TRV", Online: true, LastUpdateUtc: Now,
            CurrentTemperature: 21.0, BatteryLevel: 100);

        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("climate.batteryLevel", out var battery).Should().BeTrue(
            "BatteryLevel was provided — climate.batteryLevel must resolve as a Number");
        battery.Should().Be(100);
    }

    [Fact]
    public void Climate_batteryLevel_absent_misses_gracefully()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "TRV", Online: true, LastUpdateUtc: Now,
            CurrentTemperature: 21.0, BatteryLow: true);

        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("climate.batteryLevel", out _).Should().BeFalse(
            "BatteryLevel was null — the capability is absent");
    }

    [Fact]
    public void Exposes_the_deserialised_typed_device_graph()
    {
        var sw = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-src", "Wall switch", Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: true, Label: "Main") });

        var device = BuildDevice("Switch", sw);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.Device.Should().BeOfType<CanonicalContracts.SwitchDevice>();
        var typed = (CanonicalContracts.SwitchDevice)state.Device;
        typed.Channels.Should().ContainSingle();
        typed.Channels[0].IsOn.Should().BeTrue();
        typed.FriendlyName.Should().Be("Wall switch");
    }

    [Fact]
    public void Malformed_typed_state_reports_no_state_without_throwing()
    {
        var source = CreateSource("ext-1", "Sensor");
        var device = new LogicalDevice(Guid.NewGuid(), "Sensor", "Bedroom", roomId: null, source, Now);
        AttachState(source, "{\"temperature\":21}", JsonDocument.Parse("[1,2,3]"));

        var act = () => CanonicalDeviceStateReader.Read(device);
        act.Should().NotThrow();
        CanonicalDeviceStateReader.Read(device).Should().BeNull();
    }

    [Fact]
    public void OpenEnum_light_effect_resolves_via_TryGetOpenEnum_and_TryGetValue()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Effect: "colorloop");

        var device = BuildDevice("Light", light);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetOpenEnum("light.effect", out var effect).Should().BeTrue();
        effect.Should().Be("colorloop");

        state.TryGetText("light.effect", out _).Should().BeFalse();

        state.TryGetValue("light.effect", out var val).Should().BeTrue();
        val.Kind.Should().Be(CanonicalContracts.CapabilityKind.OpenEnum);
        val.Text.Should().Be("colorloop");
        val.ToCanonicalString().Should().Be("colorloop");
    }

    [Fact]
    public void OpenEnum_fan_presetMode_resolves_via_TryGetOpenEnum()
    {
        var fan = new CanonicalContracts.FanDevice(
            Guid.NewGuid(), "fan-src", "Ceiling Fan", Online: true, LastUpdateUtc: Now,
            IsOn: true, PresetMode: "eco");

        var device = BuildDevice("Fan", fan);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetOpenEnum("fan.presetMode", out var mode).Should().BeTrue();
        mode.Should().Be("eco");

        state.TryGetText("fan.presetMode", out _).Should().BeFalse("fan.presetMode is OpenEnum, not Text");

        state.TryGetValue("fan.presetMode", out var val).Should().BeTrue();
        val.Kind.Should().Be(CanonicalContracts.CapabilityKind.OpenEnum);
        val.Text.Should().Be("eco");
    }

    [Fact]
    public void OpenEnum_null_value_misses_gracefully()
    {
        var fan = new CanonicalContracts.FanDevice(
            Guid.NewGuid(), "fan-src", "Ceiling Fan", Online: true, LastUpdateUtc: Now,
            IsOn: true, PresetMode: null);

        var device = BuildDevice("Fan", fan);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetOpenEnum("fan.presetMode", out _).Should().BeFalse();
        state.TryGetValue("fan.presetMode", out _).Should().BeFalse();
    }

    [Fact]
    public void HapE_Light_transition_resolves_as_Number_in_seconds()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "LED Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Transition: 1.5);

        var device = BuildDevice("Light", light);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("light.transition", out var transition).Should().BeTrue(
            "light.transition must resolve via TryGetNumber (Number, seconds unit)");
        transition.Should().Be(1.5);
    }

    [Fact]
    public void HapE_Light_colorMode_resolves_as_OpenEnum()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "Smart Bulb", Online: true, LastUpdateUtc: Now,
            IsOn: true, ColorMode: "color_temp");

        var device = BuildDevice("Light", light);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetOpenEnum("light.colorMode", out var colorMode).Should().BeTrue(
            "light.colorMode must resolve via TryGetOpenEnum (OpenEnum like light.effect)");
        colorMode.Should().Be("color_temp");

        state.TryGetText("light.colorMode", out _).Should().BeFalse();
        state.TryGetEnum("light.colorMode", out _).Should().BeFalse();
    }

    [Fact]
    public void HapE_Light_absent_transition_and_colorMode_miss_gracefully()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "Desk Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: false);

        var device = BuildDevice("Light", light);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("light.transition", out _).Should().BeFalse(
            "transition absent → must miss cleanly, not throw");
        state.TryGetOpenEnum("light.colorMode", out _).Should().BeFalse(
            "colorMode absent → must miss cleanly, not throw");
    }

    [Fact]
    public void HapE_Light_ColorValue_white_channels_round_trip()
    {
        var color = new CanonicalContracts.ColorValue(
            Red: 255, Green: 128, Blue: 0,
            White: 200, WarmWhite: 180, ColdWhite: 120);
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "RGBWW Bulb", Online: true, LastUpdateUtc: Now,
            IsOn: true, Color: color);

        var device = BuildDevice("Light", light);
        var state = CanonicalDeviceStateReader.Read(device)!;

        var lightDevice = (CanonicalContracts.LightDevice)state.Device;
        lightDevice.Color.Should().NotBeNull();
        lightDevice.Color!.Red.Should().Be(255);
        lightDevice.Color.Green.Should().Be(128);
        lightDevice.Color.Blue.Should().Be(0);
        lightDevice.Color.White.Should().Be(200, "White channel must round-trip through sink serialisation");
        lightDevice.Color.WarmWhite.Should().Be(180, "WarmWhite channel must round-trip");
        lightDevice.Color.ColdWhite.Should().Be(120, "ColdWhite channel must round-trip");

        var rgbOnly = new CanonicalContracts.ColorValue(10, 20, 30);
        rgbOnly.White.Should().BeNull("existing ColorValue(r,g,b) producers must keep null white channels");
        rgbOnly.WarmWhite.Should().BeNull();
        rgbOnly.ColdWhite.Should().BeNull();
    }

    [Fact]
    public void Cover_tiltPercent_resolves_as_number()
    {
        var cover = new CanonicalContracts.CoverDevice(
            Guid.NewGuid(), "cover-src", "Venetian Blind", Online: true, LastUpdateUtc: Now,
            Position: 60,
            TiltAngle: 45,
            TiltPercent: 30);

        var device = BuildDevice("Cover", cover);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("cover.tiltPercent", out var tiltPct).Should().BeTrue("cover.tiltPercent is a Number");
        tiltPct.Should().Be(30);

        state.TryGetNumber("cover.tiltAngle", out var tiltAngle).Should().BeTrue("cover.tiltAngle is a Number");
        tiltAngle.Should().Be(45);
    }

    [Fact]
    public void Cover_deviceClass_resolves_as_enum()
    {
        var cover = new CanonicalContracts.CoverDevice(
            Guid.NewGuid(), "cover-src", "Garage Door", Online: true, LastUpdateUtc: Now,
            Position: 100,
            DeviceClass: CanonicalContracts.CoverDeviceClassTokens.Garage);

        var device = BuildDevice("Cover", cover);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("cover.deviceClass", out var token).Should().BeTrue("cover.deviceClass is an Enum");
        token.Should().Be("garage");
    }

    [Fact]
    public void Cover_opening_closing_state_tokens_accepted()
    {
        foreach (var openingToken in new[] { CanonicalContracts.CoverStateTokens.Opening, CanonicalContracts.CoverStateTokens.Closing })
        {
            var cover = new CanonicalContracts.CoverDevice(
                Guid.NewGuid(), "cover-src", "Blind", Online: true, LastUpdateUtc: Now,
                Position: 50, State: openingToken);

            var device = BuildDevice("Cover", cover);
            var state = CanonicalDeviceStateReader.Read(device)!;

            state.TryGetEnum("cover.state", out var token).Should().BeTrue($"cover.state='{openingToken}' must resolve");
            token.Should().Be(openingToken, $"the token '{openingToken}' must round-trip unchanged");
        }
    }

    [Fact]
    public void Cover_tiltPercent_null_misses_gracefully()
    {
        var cover = new CanonicalContracts.CoverDevice(
            Guid.NewGuid(), "cover-src", "Roller Shade", Online: true, LastUpdateUtc: Now,
            Position: 100, TiltPercent: null);

        var device = BuildDevice("Cover", cover);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("cover.tiltPercent", out _).Should().BeFalse("absent TiltPercent must miss, not yield 0");
    }

    [Fact]
    public void Cover_position_null_misses_gracefully()
    {
        var cover = new CanonicalContracts.CoverDevice(
            Guid.NewGuid(), "cover-src", "Position-less Blind", Online: true, LastUpdateUtc: Now,
            Position: null);

        var device = BuildDevice("Cover", cover);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("cover.position", out _).Should().BeFalse("absent Position must miss, not yield 0");
    }

    [Fact]
    public void HapE_Climate_heatingSetpoint_resolves_via_TryGetNumber()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "HVAC", Online: true, LastUpdateUtc: Now,
            HeatingSetpoint: 19.0, CoolingSetpoint: 26.0);

        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("climate.heatingSetpoint", out var heating).Should().BeTrue(
            "heatingSetpoint resolves through TryResolveClimate");
        heating.Should().Be(19.0);
        state.TryGetNumber("climate.coolingSetpoint", out var cooling).Should().BeTrue(
            "coolingSetpoint resolves through TryResolveClimate");
        cooling.Should().Be(26.0);
    }

    [Fact]
    public void HapE_Climate_currentHumidity_and_targetHumidity_resolve_via_TryGetNumber()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "HVAC", Online: true, LastUpdateUtc: Now,
            CurrentHumidity: 55.0, TargetHumidity: 50.0);

        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("climate.currentHumidity", out var current).Should().BeTrue();
        current.Should().Be(55.0);
        state.TryGetNumber("climate.targetHumidity", out var target).Should().BeTrue();
        target.Should().Be(50.0);
    }

    [Fact]
    public void HapE_Climate_fanMode_swingMode_swingHorizontalMode_resolve_via_TryGetEnum()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "HVAC", Online: true, LastUpdateUtc: Now,
            FanMode: CanonicalContracts.ClimateFanModeTokens.Auto,
            SwingMode: CanonicalContracts.ClimateSwingModeTokens.On,
            SwingHorizontalMode: CanonicalContracts.ClimateSwingModeTokens.Off);

        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("climate.fanMode", out var fanMode).Should().BeTrue();
        fanMode.Should().Be("auto");
        state.TryGetEnum("climate.swingMode", out var swingMode).Should().BeTrue();
        swingMode.Should().Be("on");
        state.TryGetEnum("climate.swingHorizontalMode", out var swingH).Should().BeTrue();
        swingH.Should().Be("off");
    }

    [Fact]
    public void HapE_Climate_absent_humidity_and_fanMode_miss_gracefully()
    {
        var climate = new CanonicalContracts.ClimateDevice(
            Guid.NewGuid(), "climate-src", "TRV", Online: true, LastUpdateUtc: Now,
            CurrentTemperature: 21.0, TargetTemperature: 20.0);

        var device = BuildDevice("Climate", climate);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetNumber("climate.currentHumidity", out _).Should().BeFalse();
        state.TryGetNumber("climate.targetHumidity", out _).Should().BeFalse();
        state.TryGetEnum("climate.fanMode", out _).Should().BeFalse();
        state.TryGetEnum("climate.swingMode", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("forward")]
    [InlineData("reverse")]
    public void Enum_fan_direction_resolves_via_TryGetEnum(string directionToken)
    {
        var fan = new CanonicalContracts.FanDevice(
            Guid.NewGuid(), "fan-src", "Ceiling Fan", Online: true, LastUpdateUtc: Now,
            IsOn: true, Direction: directionToken);

        var device = BuildDevice("Fan", fan);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("fan.direction", out var token).Should().BeTrue();
        token.Should().Be(directionToken);

        state.TryGetToggle("fan.direction", out _).Should().BeFalse("fan.direction is an Enum, not Toggle");
        state.TryGetOpenEnum("fan.direction", out _).Should().BeFalse("fan.direction is a closed Enum, not OpenEnum");

        state.TryGetValue("fan.direction", out var val).Should().BeTrue();
        val.Kind.Should().Be(CanonicalContracts.CapabilityKind.Enum);
        val.Text.Should().Be(directionToken);
    }

    [Fact]
    public void Enum_fan_direction_null_misses_gracefully()
    {
        var fan = new CanonicalContracts.FanDevice(
            Guid.NewGuid(), "fan-src", "Ceiling Fan", Online: true, LastUpdateUtc: Now,
            IsOn: true, Direction: null);

        var device = BuildDevice("Fan", fan);
        var state = CanonicalDeviceStateReader.Read(device)!;

        state.TryGetEnum("fan.direction", out _).Should().BeFalse();
        state.TryGetValue("fan.direction", out _).Should().BeFalse();
    }

    [Fact]
    public void Valve_canonical_state_round_trips()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-src", "Water Main Valve", Online: true, LastUpdateUtc: Now,
            IsOpen: true, Position: 100, BatteryLow: false);

        var state = CanonicalDeviceStateReader.Read(BuildDevice("Valve", valve));

        state.Should().NotBeNull("a persisted Valve canonical state must deserialise");
        state!.TryGetToggle("valve.isOpen", out var open).Should().BeTrue();
        open.Should().BeTrue();
        state.TryGetNumber("valve.position", out var position).Should().BeTrue();
        position.Should().Be(100);
    }

    [Fact]
    public void Siren_canonical_state_round_trips()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-src", "Garden Siren", Online: true, LastUpdateUtc: Now,
            IsOn: true, Tone: "burglar", Volume: 80, Strobe: true);

        var state = CanonicalDeviceStateReader.Read(BuildDevice("Siren", siren));

        state.Should().NotBeNull("a persisted Siren canonical state must deserialise");
        state!.TryGetToggle("siren.isOn", out var on).Should().BeTrue();
        on.Should().BeTrue();
        state.TryGetNumber("siren.volume", out var volume).Should().BeTrue();
        volume.Should().Be(80);
        state.TryGetOpenEnum("siren.tone", out var tone).Should().BeTrue();
        tone.Should().Be("burglar");
    }

    [Fact]
    public void Humidifier_canonical_state_round_trips()
    {
        var humidifier = new CanonicalContracts.HumidifierDevice(
            Guid.NewGuid(), "humidifier-src", "Bedroom Humidifier", Online: true, LastUpdateUtc: Now,
            IsOn: true, CurrentHumidity: 38, TargetHumidity: 45, Mode: "auto",
            DeviceClass: CanonicalContracts.HumidifierDeviceClassTokens.Humidifier);

        var state = CanonicalDeviceStateReader.Read(BuildDevice("Humidifier", humidifier));

        state.Should().NotBeNull("a persisted Humidifier canonical state must deserialise");
        state!.TryGetToggle("humidifier.isOn", out var on).Should().BeTrue();
        on.Should().BeTrue();
        state.TryGetNumber("humidifier.currentHumidity", out var current).Should().BeTrue();
        current.Should().Be(38);
        state.TryGetOpenEnum("humidifier.mode", out var mode).Should().BeTrue();
        mode.Should().Be("auto");
    }

    [Fact]
    public void WaterHeater_canonical_state_round_trips()
    {
        var waterHeater = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "water-heater-src", "Bathroom Water Heater", Online: true, LastUpdateUtc: Now,
            IsOn: true, CurrentTemperature: 52.5, TargetTemperature: 55, Mode: "eco", AwayMode: false);

        var state = CanonicalDeviceStateReader.Read(BuildDevice("WaterHeater", waterHeater));

        state.Should().NotBeNull("a persisted WaterHeater canonical state must deserialise");
        state!.TryGetToggle("waterheater.isOn", out var on).Should().BeTrue();
        on.Should().BeTrue("the seed reports the heater ON — the widget must not show Off");
        state.TryGetNumber("waterheater.targetTemperature", out var target).Should().BeTrue();
        target.Should().Be(55);
        state.TryGetOpenEnum("waterheater.mode", out var mode).Should().BeTrue();
        mode.Should().Be("eco");
    }

    [Fact]
    public void Vacuum_canonical_state_round_trips()
    {
        var vacuum = new CanonicalContracts.VacuumDevice(
            Guid.NewGuid(), "vacuum-src", "Robot Vacuum", Online: true, LastUpdateUtc: Now,
            Activity: CanonicalContracts.VacuumActivityTokens.Docked, FanSpeed: "standard", BatteryLevel: 100);

        var state = CanonicalDeviceStateReader.Read(BuildDevice("Vacuum", vacuum));

        state.Should().NotBeNull("a persisted Vacuum canonical state must deserialise");
        state!.TryGetEnum("vacuum.activity", out var activity).Should().BeTrue();
        activity.Should().Be("docked");
        state.TryGetNumber("vacuum.batteryLevel", out var battery).Should().BeTrue();
        battery.Should().Be(100);
    }

    [Fact]
    public void MediaPlayer_canonical_state_round_trips()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-src", "Living Room TV", Online: true, LastUpdateUtc: Now,
            State: CanonicalContracts.MediaPlayerStateTokens.Playing, Volume: 35, IsMuted: false,
            Source: "HDMI 1", MediaTitle: "Demo");

        var state = CanonicalDeviceStateReader.Read(BuildDevice("MediaPlayer", media));

        state.Should().NotBeNull("a persisted MediaPlayer canonical state must deserialise");
        state!.TryGetEnum("mediaplayer.state", out var playback).Should().BeTrue();
        playback.Should().Be("playing");
        state.TryGetNumber("mediaplayer.volume", out var volume).Should().BeTrue();
        volume.Should().Be(35);
        state.TryGetOpenEnum("mediaplayer.source", out var source).Should().BeTrue();
        source.Should().Be("HDMI 1");
    }

    [Fact]
    public void AlarmControlPanel_canonical_state_round_trips()
    {
        var alarm = new CanonicalContracts.AlarmControlPanelDevice(
            Guid.NewGuid(), "alarm-src", "Hallway Alarm Panel", Online: true, LastUpdateUtc: Now,
            State: CanonicalContracts.AlarmControlPanelStateTokens.ArmedAway, BatteryLow: false);

        var state = CanonicalDeviceStateReader.Read(BuildDevice("AlarmControlPanel", alarm));

        state.Should().NotBeNull("a persisted AlarmControlPanel canonical state must deserialise");
        state!.TryGetEnum("alarmcontrolpanel.state", out var armState).Should().BeTrue();
        armState.Should().Be("armed_away");
    }

    [Fact]
    public void Unknown_capability_kind_keeps_other_capabilities_readable_never_throws()
    {
        var switchDevice = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-src", "Living Room", Online: true, LastUpdateUtc: Now,
            Channels: [
                new(0, false, "Channel 1"),
                new(1, false, "Channel 2"),
            ]);

        var source = CreateSource("ext-1", "Switch");
        var device = new LogicalDevice(Guid.NewGuid(), "Switch", switchDevice.FriendlyName, roomId: null, source, Now);

        var descriptorJson = JsonDocument.Parse($$"""
        {
            "deviceType": 9,
            "capabilities": [
                {
                    "key": "switch.channels",
                    "kind": 5,
                    "controllable": true,
                    "label": "Channels",
                    "channels": [
                        { "number": 0, "label": "Left", "controllable": true },
                        { "number": 1, "label": "Right", "controllable": true }
                    ]
                },
                {
                    "key": "unknown.capability",
                    "kind": 999,
                    "controllable": true,
                    "label": "Unknown"
                }
            ]
        }
        """);

        AttachState(source, rawJson: "{}", typedStateJson: SerializeLikeSink(switchDevice), descriptorJson);

        var state = CanonicalDeviceStateReader.Read(device);
        state.Should().NotBeNull("descriptor with one unknown kind among readable ones should still deserialize");

        state!.TryGetToggle("switch.channels[0].isOn", out var isOn0).Should().BeTrue();
        isOn0.Should().BeFalse("Channel 0 is initialized to false");

        state.TryGetToggle("switch.channels[1].isOn", out var isOn1).Should().BeTrue();
        isOn1.Should().BeFalse("Channel 1 is initialized to false");
    }

    [Fact]
    public void Read_by_source_returns_that_sources_state_not_the_active_ones()
    {
        var primary = CreateSource("ext-active", "Light");
        var secondary = CreateSource("ext-merged", "Light");
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", roomId: null, primary, Now);
        device.AttachSource(secondary, Now);

        AttachState(primary, rawJson: "{}", typedStateJson: SerializeLikeSink(
            new CanonicalContracts.LightDevice(
                Guid.NewGuid(), "ext-active", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true)));
        AttachState(secondary, rawJson: "{}", typedStateJson: SerializeLikeSink(
            new CanonicalContracts.LightDevice(
                Guid.NewGuid(), "ext-merged", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: false)));

        var viaDevice = CanonicalDeviceStateReader.Read(device);
        var viaSecondary = CanonicalDeviceStateReader.Read(secondary);

        device.ActiveSourceId.Should().Be(primary.Id, "the active source is the one Read(LogicalDevice) projects");

        viaDevice!.Device.SourceId.Should().Be("ext-active");
        viaDevice.TryGetToggle("light.isOn", out var activeIsOn).Should().BeTrue();
        activeIsOn.Should().BeTrue();

        viaSecondary!.Device.SourceId.Should().Be("ext-merged");
        viaSecondary.TryGetToggle("light.isOn", out var mergedIsOn).Should().BeTrue();
        mergedIsOn.Should().BeFalse("the merged-away source reports its OWN state, not the active source's");
    }

    [Fact]
    public void Read_by_source_reports_no_state_when_the_source_has_no_row()
    {
        var source = CreateSource("ext-silent", "Sensor");

        CanonicalDeviceStateReader.Read(source).Should().BeNull();
    }

    private static JsonDocument SerializeLikeSink(CanonicalContracts.CanonicalDevice canonical) =>
        JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);

    private static LogicalDevice BuildDevice(string deviceType, CanonicalContracts.CanonicalDevice canonical)
    {
        var source = CreateSource("ext-1", deviceType);
        var device = new LogicalDevice(Guid.NewGuid(), deviceType, canonical.FriendlyName, roomId: null, source, Now);
        var descriptor = canonical switch
        {
            CanonicalContracts.SwitchDevice sw => new CanonicalContracts.CapabilityAvailabilityDescriptor(
                CanonicalContracts.DeviceType.Switch,
                [new CanonicalContracts.CapabilityAvailability("switch.channels", CanonicalContracts.CapabilityKind.Channel, true, "Channels")
                {
                    Channels = sw.Channels.Select(channel => new CanonicalContracts.ChannelDeclaration(
                        channel.Index, null, channel.Label ?? $"Channel {channel.Index + 1}")).ToArray(),
                }]),
            CanonicalContracts.OutletDevice outlet => new CanonicalContracts.CapabilityAvailabilityDescriptor(
                CanonicalContracts.DeviceType.Outlet,
                [new CanonicalContracts.CapabilityAvailability("outlet.channels", CanonicalContracts.CapabilityKind.Channel, true, "Channels")
                {
                    Channels = outlet.Channels.Select(channel => new CanonicalContracts.ChannelDeclaration(
                        channel.Index, null, channel.Label ?? $"Channel {channel.Index + 1}")).ToArray(),
                }]),
            _ => null,
        };
        var descriptorJson = descriptor is null
            ? null
            : JsonSerializer.SerializeToDocument(descriptor, CanonicalContracts.CapabilityDescriptorSerialization.Options);
        AttachState(source, rawJson: "{}", typedStateJson: SerializeLikeSink(canonical), descriptorJson);
        return device;
    }

    private static DeviceSource CreateSource(string externalId, string deviceType) =>
        new(PluginInstanceId, externalId, deviceType, firmwareVersion: "1.0", Now);

    private static void AttachState(DeviceSource source, string rawJson, JsonDocument? typedStateJson, JsonDocument? descriptorJson = null)
    {
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse(rawJson), Now, Now, typedStateJson, descriptorJson);
        var nav = typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState), BindingFlags.Public | BindingFlags.Instance)!;
        nav.SetValue(source, state);
    }
}
