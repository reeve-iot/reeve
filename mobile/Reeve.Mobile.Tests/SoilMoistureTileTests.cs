using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class SoilMoistureTileTests
{
    private static readonly Guid DeviceId = Guid.Parse("dddddddd-eeee-ffff-0000-111111111111");
    private static readonly Guid RoomId = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly DateTimeOffset CapturedAt = new(2026, 8, 22, 18, 30, 0, TimeSpan.Zero);

    private static CanonicalCapabilityStateValue Number(double n) => new(CapabilityKind.Number, Number: n);

    private static CapabilityAvailability NumberCap(string key, string label, string? unit) =>
        new(key, CapabilityKind.Number, Controllable: false, label, Unit: unit);

    private static TypedDeviceSummaryResponse Device(
        CapabilityAvailability[] capabilities,
        (string Key, CanonicalCapabilityStateValue? Value)[] state)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in state)
        {
            map[key] = value;
        }

        return new TypedDeviceSummaryResponse(
            Id: DeviceId,
            SourceId: "src-1",
            FriendlyName: "Czujnik wilgotnosci 1",
            DeviceType: "sensor",
            Availability: "online",
            RoomId: RoomId,
            RoomName: "Balkon",
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: CapturedAt,
            LastSeenAtUtc: CapturedAt,
            Freshness: "fresh",
            IsControllable: false,
            EffectiveAccess: new EffectiveDeviceAccessResponse(DeviceId, true, false, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(DeviceType.Sensor, capabilities),
            CanonicalState: map);
    }

    private static TypedDeviceSummaryResponse Probe(double soilPercent) => Device(
        [
            NumberCap("sensor.temperature", "Temperature", "celsius"),
            NumberCap("sensor.humidity", "Humidity", "percent"),
            NumberCap("sensor.illuminance", "Illuminance", "lux"),
            NumberCap("sensor.batteryLevel", "Battery level", "percent"),
            NumberCap(SoilMoisture.CapabilityKey, "Soil moisture", "percent"),
        ],
        [
            ("sensor.temperature", Number(16.3)),
            ("sensor.humidity", Number(90)),
            ("sensor.illuminance", Number(0)),
            ("sensor.batteryLevel", Number(100)),
            (SoilMoisture.CapabilityKey, Number(soilPercent)),
        ]);

    [Fact]
    public void Soil_moisture_is_the_hero_numeral_not_the_temperature()
    {
        var tile = DeviceTileState.From(Probe(34), CapturedAt);

        tile.Hero.Should().Be("34\u00a0%");
    }

    [Fact]
    public void The_hero_carries_the_watering_band_so_the_head_can_colour_it()
    {
        DeviceTileState.From(Probe(12), CapturedAt).Moisture.Should().Be(SoilMoistureLevel.Dry);
        DeviceTileState.From(Probe(34), CapturedAt).Moisture.Should().Be(SoilMoistureLevel.Low);
        DeviceTileState.From(Probe(55), CapturedAt).Moisture.Should().Be(SoilMoistureLevel.Ok);
        DeviceTileState.From(Probe(100), CapturedAt).Moisture.Should().Be(SoilMoistureLevel.Wet);
    }

    [Fact]
    public void The_band_carries_no_words_so_the_status_line_stays_a_quantity_line()
    {
        var tile = DeviceTileState.From(Probe(12), CapturedAt);

        tile.StatusLine.Should().NotContainAny("water", "Water", "dry", "Dry", "podlej");
    }

    [Fact]
    public void The_status_line_carries_the_next_reading_by_importance_never_the_hero_again()
    {
        var tile = DeviceTileState.From(Probe(34), CapturedAt);

        tile.StatusLine.Should().Contain("16.3\u00a0°C");
        tile.StatusLine.Should().NotContain("34");
    }

    [Fact]
    public void An_offline_probe_pins_the_soil_reading_as_its_hero_too()
    {
        var tile = DeviceTileState.From(Probe(34) with { Availability = "Offline" }, CapturedAt);

        tile.Visual.Should().Be(DeviceTileVisualState.OfflineStale);
        tile.Hero.Should().Be("34\u00a0%");
    }

    [Fact]
    public void A_sensor_without_soil_moisture_keeps_temperature_as_its_hero_and_has_no_band()
    {
        var thermometer = Device(
            [NumberCap("sensor.temperature", "Temperature", "celsius"), NumberCap("sensor.humidity", "Humidity", "percent")],
            [("sensor.temperature", Number(21.4)), ("sensor.humidity", Number(48))]);

        var tile = DeviceTileState.From(thermometer, CapturedAt);

        tile.Hero.Should().Be("21.4\u00a0°C");
        tile.Moisture.Should().BeNull();
    }

    [Fact]
    public void A_declared_but_unreported_soil_probe_falls_back_to_the_next_reading()
    {
        var probe = Device(
            [
                NumberCap("sensor.temperature", "Temperature", "celsius"),
                NumberCap(SoilMoisture.CapabilityKey, "Soil moisture", "percent"),
            ],
            [("sensor.temperature", Number(16.3))]);

        var tile = DeviceTileState.From(probe, CapturedAt);

        tile.Hero.Should().Be("16.3\u00a0°C");
        tile.Moisture.Should().BeNull();
    }
}
