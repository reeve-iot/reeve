using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Entities;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public class CanonicalDeviceStateReaderRoundTripTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-03T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public void Sink_written_state_round_trips_through_the_canonical_wire_reader()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-src", "Bedroom", Online: true, LastUpdateUtc: Now,
            Temperature: 21.5, Humidity: 47.5, MotionDetected: true, BatteryLevel: 88);

        var device = BuildDevice("Sensor", sensor);

        var state = CanonicalDeviceStateReader.Read(device);
        state.Should().NotBeNull("a sink-written TypedStateJson must read back through CanonicalWire");

        state!.TryGetNumber("sensor.temperature", out var temp).Should().BeTrue();
        temp.Should().Be(21.5);

        state.TryGetNumber("sensor.humidity", out var humidity).Should().BeTrue();
        humidity.Should().Be(47.5);

        state.TryGetToggle("sensor.motionDetected", out var motion).Should().BeTrue();
        motion.Should().BeTrue();

        state.TryGetNumber("sensor.batteryLevel", out var battery).Should().BeTrue();
        battery.Should().Be(88);
    }

    [Fact]
    public void Enum_valued_capability_survives_the_wire_round_trip_as_its_canonical_token()
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-src", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: CanonicalContracts.LockStateTokens.Jammed,
            BatteryLevel: 55);

        var device = BuildDevice("Lock", lockDevice);

        var state = CanonicalDeviceStateReader.Read(device);
        state.Should().NotBeNull();

        state!.TryGetEnum("lock.lockState", out var token).Should().BeTrue();
        token.Should().Be("jammed");

        state.TryGetNumber("lock.batteryLevel", out var battery).Should().BeTrue();
        battery.Should().Be(55);
    }

    [Fact]
    public void State_read_refuses_isOff_channel_member()
    {
        var switchDevice = new CanonicalContracts.SwitchDevice(Guid.NewGuid(), "switch-src", "Switch",
            Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: true, Label: "Relay") });
        var state = CanonicalDeviceStateReader.Read(BuildDevice("Switch", switchDevice));

        state.Should().NotBeNull();
        state!.TryGetToggle("switch.channels[0].isOff", out _).Should().BeFalse();
        state.GetKind("switch.channels[0].power").Should().BeNull();
    }

    [Fact]
    public void Read_is_identical_whether_the_sink_omitted_nulls_or_wrote_them()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-src", "Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: true, Brightness: 80, ColorTemperature: null, Color: null);

        var omitNullsJson = JsonSerializer.SerializeToDocument(light, light.GetType(), SinkOptions);
        var writeNullsJson = JsonSerializer.SerializeToDocument(
            light, light.GetType(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never });

        var fromOmit = ReadFrom("Light", light.FriendlyName, omitNullsJson);
        var fromWrite = ReadFrom("Light", light.FriendlyName, writeNullsJson);

        fromOmit.Should().NotBeNull();
        fromWrite.Should().NotBeNull();

        fromOmit!.TryGetToggle("light.isOn", out var onA).Should().BeTrue();
        fromWrite!.TryGetToggle("light.isOn", out var onB).Should().BeTrue();
        onA.Should().BeTrue();
        onB.Should().Be(onA, "the reader deserialises identically regardless of the writer's ignore-null policy");

        fromOmit.TryGetNumber("light.brightness", out var brightA).Should().BeTrue();
        fromWrite.TryGetNumber("light.brightness", out var brightB).Should().BeTrue();
        brightA.Should().Be(80);
        brightB.Should().Be(brightA);
    }

    [Fact]
    public void Reader_uses_the_shared_canonical_wire_instance()
    {
        var field = typeof(CanonicalDeviceStateReader).GetField(
            "StateSerializerOptions", BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("the reader must hold its deserialiser options in a static field");

        var options = field!.GetValue(null);
        options.Should().BeSameAs(
            JsonSerializerOptionsDefaults.CanonicalWire,
            "the reader must deserialise through the single blessed CanonicalWire instance");
    }

    [Fact]
    public void Light_effect_speed_survives_the_json_round_trip()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fx", "Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Effect: "rainbow")
        { EffectSpeed = 40 };

        var device = BuildDevice("Light", light);
        var reader = CanonicalDeviceStateReader.Read(device);

        reader.Should().NotBeNull();
        reader!.TryGetNumber("light.effectSpeed", out var speed).Should().BeTrue();
        speed.Should().Be(40);
    }

    [Fact]
    public void Light_music_mode_and_effect_survive_the_json_round_trip()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fx", "Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Effect: "rainbow")
        { MusicMode = true, MusicEffect = "pulse" };

        var device = BuildDevice("Light", light);
        var reader = CanonicalDeviceStateReader.Read(device);

        reader.Should().NotBeNull();
        reader!.TryGetToggle("light.musicMode", out var on).Should().BeTrue();
        on.Should().BeTrue();
        reader.TryGetOpenEnum("light.musicEffect", out var effect).Should().BeTrue();
        effect.Should().Be("pulse");
    }

    private static CanonicalDeviceState? ReadFrom(string deviceType, string friendlyName, JsonDocument typedStateJson)
    {
        var source = CreateSource("ext-1", deviceType);
        var device = new LogicalDevice(Guid.NewGuid(), deviceType, friendlyName, roomId: null, source, Now);
        AttachState(source, typedStateJson);
        return CanonicalDeviceStateReader.Read(device);
    }

    private static LogicalDevice BuildDevice(string deviceType, CanonicalContracts.CanonicalDevice canonical)
    {
        var typedStateJson = JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);
        var source = CreateSource("ext-1", deviceType);
        var device = new LogicalDevice(Guid.NewGuid(), deviceType, canonical.FriendlyName, roomId: null, source, Now);
        AttachState(source, typedStateJson);
        return device;
    }

    private static DeviceSource CreateSource(string externalId, string deviceType) =>
        new(PluginInstanceId, externalId, deviceType, firmwareVersion: "1.0", Now);

    private static void AttachState(DeviceSource source, JsonDocument typedStateJson)
    {
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse("{}"), Now, Now, typedStateJson);
        var nav = typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState), BindingFlags.Public | BindingFlags.Instance)!;
        nav.SetValue(source, state);
    }
}
