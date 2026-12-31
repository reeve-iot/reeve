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
