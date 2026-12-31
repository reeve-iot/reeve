using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed partial class DeviceTileStateTests
{
    private static TypedDeviceSummaryResponse Choosing(TypedDeviceSummaryResponse device, params string[] keys) =>
        device with
        {
            BasicTilePreferences = new BasicTilePreferencesDto(
                "auto", BasicTileStateLineDto.FromKeys(keys), BasicTileVisibility.Auto),
        };

    private static TypedDeviceSummaryResponse Climbing() => Sensor(
        ("sensor.temperature", "Temperature", "celsius", 21),
        ("sensor.humidity", "Humidity", "percent_relative_humidity", 55),
        ("sensor.pressure", "Pressure", "hectopascal", 1000));

    [Fact]
    public void A_chosen_number_takes_the_big_field()
    {
        var tile = Tile(Choosing(Climbing(), "sensor.humidity"));

        tile.Hero.Should().Be($"55{Nb}%");
        tile.StatusLine.Should().BeEmpty();
        tile.CompactLine.Should().Be($"Humidity 55{Nb}%");
    }

    [Fact]
    public void A_chosen_state_word_goes_to_the_second_line()
    {
        var sensor = Device(
            "sensor", DeviceType.Sensor,
            [NumberCap("sensor.temperature", "Temperature", "celsius"), new("sensor.contactOpen", CapabilityKind.Toggle, false, "Contact")],
            [("sensor.temperature", Number(21)), ("sensor.contactOpen", Toggle(true))]);

        var tile = Tile(Choosing(sensor, "sensor.contactOpen"));

        tile.Hero.Should().BeNull();
        tile.StatusLine.Should().Be("Open");
    }

    [Fact]
    public void Several_choices_keep_the_order_of_the_user()
    {
        var tile = Tile(Choosing(Climbing(), "sensor.pressure", "sensor.humidity"));

        tile.Hero.Should().Be(CanonicalValueFormatter.Number(1000, "hectopascal"));
        tile.StatusLine.Should().Be($"Humidity 55{Nb}%");
        tile.CompactLine.Should().Be($"Pressure {CanonicalValueFormatter.Number(1000, "hectopascal")} · Humidity 55{Nb}%");
    }

    [Fact]
    public void Without_a_choice_the_order_of_the_phone_applies()
    {
        var tile = Tile(Climbing());

        tile.Hero.Should().Be(CanonicalValueFormatter.Number(21, "celsius"));
        tile.StatusLine.Should().Be($"Humidity 55{Nb}%");
        tile.CompactLine.Should().Be(tile.StatusLine);
    }

    [Fact]
    public void A_chosen_reading_the_device_no_longer_has_is_skipped()
    {
        var one = Tile(Choosing(Climbing(), "sensor.co2", "sensor.humidity"));
        var none = Tile(Choosing(Climbing(), "sensor.co2", "outlet.channels[0].brightness"));

        one.Hero.Should().Be($"55{Nb}%");
        one.StatusLine.Should().BeEmpty();
        none.Hero.Should().Be(Tile(Climbing()).Hero);
        none.StatusLine.Should().Be(Tile(Climbing()).StatusLine);
    }

    [Fact]
    public void A_tile_with_a_switch_speaks_the_chosen_number_beside_its_state_word()
    {
        var tile = Tile(Choosing(Light(on: true, brightness: 80), "light.brightness"));

        tile.CanToggle.Should().BeTrue();
        tile.Hero.Should().BeNull();
        tile.StatusLine.Should().Be($"On · Level 80{Nb}%");
    }

    [Fact]
    public void An_offline_tile_reads_offline_whatever_the_choice()
    {
        var tile = Tile(Choosing(Climbing(), "sensor.humidity") with { Availability = "Offline" });

        tile.StatusLine.Should().StartWith("Offline");
        tile.CompactLine.Should().Be(tile.StatusLine);
    }

    [Theory]
    [InlineData("sensor", "sensor.contactOpen", "Open")]
    [InlineData("sensor", "sensor.motionDetected", "Motion")]
    [InlineData("sensor", "sensor.leakDetected", "Wet")]
    [InlineData("gasdetector", "gasdetector.gasDetected", "Gas")]
    public void A_detector_keeps_its_state_word_before_the_chosen_number(string deviceType, string detection, string word)
    {
        var detector = Device(
            deviceType,
            deviceType == "sensor" ? DeviceType.Sensor : DeviceType.GasDetector,
            [NumberCap("sensor.batteryLevel", "Battery", "percent"), new(detection, CapabilityKind.Toggle, false, "Detection")],
            [("sensor.batteryLevel", Number(90)), (detection, Toggle(true))]);

        var tile = Tile(Choosing(detector, "sensor.batteryLevel"));

        tile.Hero.Should().Be($"90{Nb}%");
        tile.StatusLine.Should().Be(word);
        tile.CompactLine.Should().Be($"{word} · Battery 90{Nb}%");
    }

    [Fact]
    public void A_chosen_detection_is_not_said_twice()
    {
        var door = Device(
            "sensor", DeviceType.Sensor,
            [new("sensor.contactOpen", CapabilityKind.Toggle, false, "Contact")],
            [("sensor.contactOpen", Toggle(true))]);

        Tile(Choosing(door, "sensor.contactOpen")).CompactLine.Should().Be("Open");
    }

    [Fact]
    public void A_moving_cover_does_not_repeat_its_chosen_state()
    {
        var cover = Device(
            "cover", DeviceType.Cover,
            [NumberCap("cover.position", "Position", "percent"), EnumCap("cover.state", "State")],
            [("cover.position", Number(40)), ("cover.state", Token("opening"))]);

        Tile(Choosing(cover, "cover.state")).StatusLine.Should().Be($"Opening · 40{Nb}% open");
    }

    [Fact]
    public void A_chosen_reading_with_the_same_word_as_the_state_is_not_said_twice()
    {
        var thermostat = Device(
            "climate", DeviceType.Climate,
            [EnumCap("climate.mode", "Mode"), EnumCap("climate.runningState", "Running state")],
            [("climate.mode", Token("heat")), ("climate.runningState", Token("heat"))]);

        Tile(Choosing(thermostat, "climate.mode")).StatusLine.Should().Be("Heat");
    }

    private static TypedDeviceSummaryResponse SmokeCo(bool smoke, bool co, string? alarm)
    {
        var capabilities = new List<CapabilityAvailability>
        {
            new("smokecodetector.smokeDetected", CapabilityKind.Toggle, false, "Smoke detected"),
            new("smokecodetector.coDetected", CapabilityKind.Toggle, false, "CO detected"),
            NumberCap("smokecodetector.batteryLevel", "Battery", "percent"),
        };
        var state = new List<(string, CanonicalCapabilityStateValue?)>
        {
            ("smokecodetector.smokeDetected", Toggle(smoke)),
            ("smokecodetector.coDetected", Toggle(co)),
            ("smokecodetector.batteryLevel", Number(90)),
        };
        if (alarm is not null)
        {
            capabilities.Add(EnumCap("smokecodetector.alarmState", "Alarm state"));
            state.Add(("smokecodetector.alarmState", Token(alarm)));
        }

        return Device("smokecodetector", DeviceType.SmokeCoDetector, [.. capabilities], [.. state]);
    }

    [Theory]
    [InlineData(false, true, null, "CO")]
    [InlineData(false, true, "normal", "CO")]
    [InlineData(false, true, "warning", "CO · Warning")]
    [InlineData(false, false, "critical", "Critical")]
    [InlineData(true, true, null, "Smoke · CO")]
    [InlineData(true, false, "critical", "Smoke · Critical")]
    [InlineData(false, false, null, "Clear")]
    public void A_smoke_and_co_detector_leads_with_its_alarm(bool smoke, bool co, string? alarm, string line)
    {
        var plain = Tile(SmokeCo(smoke, co, alarm));
        var chosen = Tile(Choosing(SmokeCo(smoke, co, alarm), "smokecodetector.batteryLevel"));

        plain.StatusLine.Should().Be(line);
        plain.CompactLine.Should().Be(line);
        chosen.Hero.Should().Be($"90{Nb}%");
        chosen.StatusLine.Should().Be(line);
        chosen.CompactLine.Should().Be($"{line} · Battery 90{Nb}%");
    }

    [Theory]
    [InlineData(true, "normal", "CO")]
    [InlineData(true, "critical", "CO · Critical")]
    [InlineData(false, "normal", "Normal")]
    public void A_chosen_alarm_state_is_not_called_normal_beside_a_detection(bool co, string alarm, string line)
    {
        var tile = Tile(Choosing(SmokeCo(false, co, alarm), "smokecodetector.alarmState"));

        tile.StatusLine.Should().Be(line);
        tile.CompactLine.Should().Be(line);
    }

    [Theory]
    [InlineData("sensor.tamperDetected")]
    [InlineData("sensor.batteryLow")]
    public void A_chosen_false_reading_is_not_said_beside_a_leak(string chosen)
    {
        var sensor = Device(
            "sensor", DeviceType.Sensor,
            [
                new("sensor.leakDetected", CapabilityKind.Toggle, false, "Leak"),
                new(chosen, CapabilityKind.Toggle, false, "Chosen"),
            ],
            [("sensor.leakDetected", Toggle(true)), (chosen, Toggle(false))]);

        Tile(Choosing(sensor, chosen)).CompactLine.Should().Be("Wet");
    }

    [Fact]
    public void A_true_detection_is_not_hidden_by_a_false_one_or_a_reading()
    {
        var sensor = Device(
            "sensor", DeviceType.Sensor,
            [
                NumberCap("sensor.temperature", "Temperature", "celsius"),
                NumberCap("sensor.humidity", "Humidity", "percent_relative_humidity"),
                new("sensor.motionDetected", CapabilityKind.Toggle, false, "Motion"),
                new("sensor.tamperDetected", CapabilityKind.Toggle, false, "Tamper"),
            ],
            [
                ("sensor.temperature", Number(21)), ("sensor.humidity", Number(55)),
                ("sensor.motionDetected", Toggle(false)), ("sensor.tamperDetected", Toggle(true)),
            ]);

        Tile(sensor).StatusLine.Should().Be("Tampered");
        Tile(Choosing(sensor, "sensor.motionDetected")).StatusLine.Should().Be("Tamper · Clear");
        Tile(Choosing(sensor, "sensor.humidity")).CompactLine.Should().Be($"Tamper · Humidity 55{Nb}%");
    }

    [Fact]
    public void The_sheet_header_does_not_follow_the_reading_choice_of_the_tile()
    {
        var detail = TestData.CreateDeviceDetail(DeviceId) with
        {
            DeviceType = "light",
            Availability = "online",
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(
                DeviceType.Light, [OnCap("light.isOn"), LevelCap("light.brightness")]),
            CanonicalState = State(("light.isOn", Toggle(true)), ("light.brightness", Number(80))),
        };
        var chosen = detail with
        {
            BasicTilePreferences = new BasicTilePreferencesDto(
                "auto", BasicTileStateLineDto.FromKeys(["light.brightness"]), BasicTileVisibility.Auto),
        };

        DeviceSheetHeader.From(chosen, Now).StatusLine.Should().Be(DeviceSheetHeader.From(detail, Now).StatusLine);
    }
}
