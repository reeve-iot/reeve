using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TypedDeviceSnapshotsTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_switch_snapshot_carries_its_identity_and_one_typed_key_per_gang()
    {
        var logicalId = Guid.NewGuid();
        var device = new SwitchDevice(Guid.NewGuid(), "sw-1", "Hall", Online: true, At,
            [new SwitchChannel(0, true), new SwitchChannel(1, false)], Backlight: true);

        var snapshot = TypedDeviceSnapshots.Build(
            logicalId, "sw-1", "Switch", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At,
            SwitchDescriptor(new ChannelDeclaration(0, "first", "First"), new ChannelDeclaration(1, "second", "Second")));

        snapshot.LogicalDeviceId.Should().Be(logicalId);
        snapshot.SourceId.Should().Be("sw-1");
        snapshot.DeviceType.Should().Be("Switch");
        snapshot.Online.Should().BeTrue();
        snapshot.CapturedAtUtc.Should().Be(At);
        snapshot.Properties.Keys.Should().BeEquivalentTo(["state", "state_l2", "backlight_mode"]);
        snapshot.Properties["state"].ValueKind.Should().Be(JsonValueKind.True);
        snapshot.Properties["state_l2"].ValueKind.Should().Be(JsonValueKind.False);
    }

    [Fact]
    public void Two_gangs_reporting_the_same_index_keep_the_last_reading()
    {
        var device = new SwitchDevice(Guid.NewGuid(), "sw-2", "Hall", Online: true, At,
            [new SwitchChannel(0, true), new SwitchChannel(0, false)]);

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "sw-2", "Switch", DeviceAvailability.Offline, CanonicalDeviceStateReader.From(device), At,
            SwitchDescriptor(new ChannelDeclaration(0, "first", "First")));

        snapshot.Online.Should().BeFalse();
        snapshot.Properties["state"].ValueKind.Should().Be(JsonValueKind.False);
    }

    [Fact]
    public void A_light_snapshot_omits_what_the_light_does_not_report_and_keeps_numbers_numeric()
    {
        var device = new LightDevice(Guid.NewGuid(), "light-1", "Lamp", Online: true, At,
            IsOn: true, Brightness: 128, Color: new ColorValue(255, 10, 0));

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "light-1", "Light", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At);

        snapshot.Properties.Keys.Should().BeEquivalentTo(["on", "brightness", "colorR", "colorG", "colorB"]);
        snapshot.Properties["brightness"].GetInt32().Should().Be(128);
        snapshot.Properties["colorG"].GetInt32().Should().Be(10);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e400")]
    public void A_non_finite_unmapped_number_is_left_out_like_any_other_unreadable_number(string raw)
    {
        var device = new SwitchDevice(Guid.NewGuid(), "sw-4", "Hall", Online: true, At,
            [new SwitchChannel(0, true)],
            UnmappedProperties:
            [
                new CanonicalUnmappedProperty("power", UnmappedPropertyValueType.Number, raw),
                new CanonicalUnmappedProperty("voltage", UnmappedPropertyValueType.Number, "230"),
            ]);

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "sw-4", "Switch", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At,
            SwitchDescriptor(new ChannelDeclaration(0, "first", "First")));

        snapshot.Properties.Keys.Should().BeEquivalentTo(["state", "voltage"],
            "a value JSON cannot carry is dropped on its own, not by failing the snapshot and the batch behind it");
    }

    [Fact]
    public void Unmapped_properties_are_typed_by_their_declared_kind_and_never_shadow_a_canonical_member()
    {
        UnmappedPropertyValueType Bool = UnmappedPropertyValueType.Boolean, Number = UnmappedPropertyValueType.Number,
            Json = UnmappedPropertyValueType.Json, Text = UnmappedPropertyValueType.String;
        var device = new SwitchDevice(Guid.NewGuid(), "sw-3", "Hall", Online: true, At,
            [new SwitchChannel(0, true)],
            UnmappedProperties:
            [
                new CanonicalUnmappedProperty("state", Text, "OFF"),
                new CanonicalUnmappedProperty("child_lock", Bool, "true"),
                new CanonicalUnmappedProperty("child_lock", Bool, "false"),
                new CanonicalUnmappedProperty("voltage", Number, "229.5"),
                new CanonicalUnmappedProperty("not_a_number", Number, "high"),
                new CanonicalUnmappedProperty("not_a_bool", Bool, "sometimes"),
                new CanonicalUnmappedProperty("missing", Text, null),
                new CanonicalUnmappedProperty("schedule", Json, """{"days":[1,2],"at":"07:00"}"""),
                new CanonicalUnmappedProperty("broken", Json, "{oops"),
                new CanonicalUnmappedProperty("label", Text, "Kitchen °C"),
            ]);

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "sw-3", "Switch", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At,
            SwitchDescriptor(new ChannelDeclaration(0, "first", "First")));

        var props = snapshot.Properties;
        props.Keys.Should().BeEquivalentTo(["state", "child_lock", "voltage", "schedule", "broken", "label"]);
        props["state"].ValueKind.Should().Be(JsonValueKind.True, "the canonical gang state wins over the vendor copy");
        props["child_lock"].ValueKind.Should().Be(JsonValueKind.True, "the first unmapped entry for a key wins");
        props["voltage"].GetDouble().Should().Be(229.5);
        props["schedule"].GetProperty("days").GetArrayLength().Should().Be(2);
        props["broken"].GetString().Should().Be("{oops", "unparseable JSON is still delivered, as text");
        props["label"].GetString().Should().Be("Kitchen °C");
    }

    [Fact]
    public void A_switch_snapshot_does_not_carry_state_for_an_undeclared_channel()
    {
        var device = new SwitchDevice(Guid.NewGuid(), "sw-5", "Hall", Online: true, At,
            [new SwitchChannel(0, true), new SwitchChannel(9, false)]);

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "sw-5", "Switch", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At,
            SwitchDescriptor(new ChannelDeclaration(0, "first", "First")));

        snapshot.Properties.Keys.Should().ContainSingle().Which.Should().Be("state");
    }

    [Fact]
    public void An_outlet_snapshot_carries_declared_channels_and_falls_back_to_the_first_channel_reading_power()
    {
        var device = new OutletDevice(Guid.NewGuid(), "outlet-1", "Plug", Online: true, At,
            [new OutletChannel(0, true), new OutletChannel(1, false, new PowerSpec(12.5, 3, 230, null))]);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels") { Channels = [new ChannelDeclaration(0, "first", "First")] }]);

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "outlet-1", "Outlet", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At, descriptor);

        snapshot.Properties.Keys.Should().BeEquivalentTo(["state", "power", "energy", "voltage"]);
        snapshot.Properties["state"].ValueKind.Should().Be(JsonValueKind.True);
        snapshot.Properties["power"].GetDouble().Should().Be(12.5);
    }

    [Fact]
    public void An_outlet_snapshot_prefers_the_device_power_reading_over_a_channel_one()
    {
        var device = new OutletDevice(Guid.NewGuid(), "outlet-2", "Plug", Online: true, At,
            [new OutletChannel(0, true, new PowerSpec(1, null, null, null))], new PowerSpec(40, null, null, 0.2));

        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), "outlet-2", "Outlet", DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At);

        snapshot.Properties.Keys.Should().BeEquivalentTo(["power", "current"]);
        snapshot.Properties["power"].GetDouble().Should().Be(40);
    }

    public static TheoryData<CanonicalDevice, string> ReportedStateOfEveryActuatorType => new()
    {
        {
            new CoverDevice(Guid.NewGuid(), "cover-1", "Blind", Online: true, At, Position: 40, State: "opening", Moving: true,
                TiltAngle: 90, BatteryLow: false, TiltPercent: 25, DeviceClass: "blind"),
            """{"position":40,"state":"opening","moving":true,"tiltAngle":90,"tiltPercent":25,"deviceClass":"blind","batteryLow":false}"""
        },
        {
            new LockDevice(Guid.NewGuid(), "lock-1", "Front door", Online: true, At, LockState: "unlocked", BatteryLevel: 87.5,
                BatteryLow: false, DoorState: "open", ChangedBy: "keypad"),
            """{"lockState":"unlocked","doorState":"open","changedBy":"keypad","batteryLevel":87.5,"batteryLow":false}"""
        },
        {
            new FanDevice(Guid.NewGuid(), "fan-1", "Ceiling fan", Online: true, At, IsOn: true, FanMode: "high", Oscillating: true,
                BatteryLow: false, Percent: 70, PresetMode: "breeze", Direction: "forward"),
            """{"on":true,"fanMode":"high","percent":70,"presetMode":"breeze","oscillating":true,"direction":"forward","batteryLow":false}"""
        },
        {
            new AirPurifierDevice(Guid.NewGuid(), "purifier-1", "Purifier", Online: true, At, IsOn: true, FanMode: "auto", Oscillating: true,
                Percent: 60, PresetMode: "sleep", Direction: "forward", Temperature: 21.5, Humidity: 45, Co2: 800, Voc: 120, Pm1: 3,
                Pm25: 8.5, Pm10: 12, Formaldehyde: 0.02, AirQualityIndex: 42, AirQuality: "good", HepaFilterLife: 72, CarbonFilterLife: 90,
                HepaFilterChange: "warning", CarbonFilterChange: "ok", Command: "reset_hepa_filter"),
            """{"on":true,"fanMode":"auto","percent":60,"presetMode":"sleep","oscillating":true,"direction":"forward","temperature":21.5,"humidity":45,"co2":800,"voc":120,"pm1":3,"pm25":8.5,"pm10":12,"formaldehyde":0.02,"airQualityIndex":42,"airQuality":"good","hepaFilterLife":72,"carbonFilterLife":90,"hepaFilterChange":"warning","carbonFilterChange":"ok"}"""
        },
    };

    [Theory]
    [MemberData(nameof(ReportedStateOfEveryActuatorType))]
    public void An_actuator_snapshot_carries_every_member_its_device_reports(CanonicalDevice device, string expectedJson)
    {
        var snapshot = TypedDeviceSnapshots.Build(
            Guid.NewGuid(), device.SourceId, device.Type.ToString(), DeviceAvailability.Online, CanonicalDeviceStateReader.From(device), At);

        using var expected = JsonDocument.Parse(expectedJson);
        snapshot.Properties.Keys.Should().BeEquivalentTo(expected.RootElement.EnumerateObject().Select(p => p.Name));
        foreach (var member in expected.RootElement.EnumerateObject())
        {
            snapshot.Properties[member.Name].GetRawText().Should().Be(member.Value.GetRawText(), member.Name);
        }
    }

    private static CapabilityAvailabilityDescriptor SwitchDescriptor(params ChannelDeclaration[] channels) =>
        new(DeviceType.Switch,
        [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels") { Channels = channels }]);
}
