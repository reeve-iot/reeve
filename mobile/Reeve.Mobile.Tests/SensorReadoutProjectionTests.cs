using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class SensorReadoutProjectionTests
{
    private static ReadingControlRow Row(string key, string label, string valueDisplay, string? unit) =>
        new(key, label, CapabilityKind.Number, valueDisplay, unit);

    private static ReadingControlRow[] Probe(string soilDisplay = "34 %") =>
    [
        Row("sensor.temperature", "Temperature", "16.3 °C", "celsius"),
        Row("sensor.humidity", "Humidity", "90 %", "percent"),
        Row("sensor.illuminance", "Illuminance", "0 lx", "lux"),
        Row("sensor.batteryLevel", "Battery level", "100 %", "percent"),
        Row(SoilMoisture.CapabilityKey, "Soil moisture", soilDisplay, "percent"),
    ];

    [Fact]
    public void Soil_moisture_becomes_the_hero_of_a_plant_probe()
    {
        var readout = SensorReadoutProjection.From(Probe());

        readout.HeroValue.Should().Be("34");
        readout.HeroUnit.Should().Be("%");
    }

    [Fact]
    public void Every_measurement_survives_so_none_falls_off_a_fixed_size_row()
    {
        var readout = SensorReadoutProjection.From(Probe());

        readout.Cells.Select(cell => cell.Label).Should().Equal("Temperature", "Humidity", "Illuminance");
    }

    [Fact]
    public void The_battery_is_a_quiet_line_never_a_cell_or_the_headline()
    {
        var readout = SensorReadoutProjection.From(Probe());

        readout.Meta.Should().Equal("Battery 100 %");
        readout.Cells.Select(cell => cell.Label).Should().NotContain("Battery level");
    }

    [Fact]
    public void A_sensor_without_a_battery_has_no_quiet_line()
    {
        var readout = SensorReadoutProjection.From([
            Row("sensor.temperature", "Temperature", "21.4 °C", "celsius"),
            Row("sensor.humidity", "Humidity", "48 %", "percent"),
        ]);

        readout.Meta.Should().BeEmpty();
    }

    [Fact]
    public void Link_quality_is_a_diagnostic_so_only_Advanced_shows_it()
    {
        ReadingControlRow[] rows =
        [
            Row("sensor.temperature", "Temperature", "21.4 °C", "celsius"),
            Row("sensor.batteryLevel", "Battery level", "93 %", "percent"),
            Row("sensor.linkQuality", "Link quality", "120", null),
        ];

        SensorReadoutProjection.From(rows, ViewMode.Basic).Meta.Should().Equal("Battery 93 %");
        SensorReadoutProjection.From(rows, ViewMode.Advanced).Meta.Should().Equal("Battery 93 %", "Link quality 120");
    }

    [Fact]
    public void A_link_quality_that_is_the_only_reading_leads_in_Advanced_and_never_in_Basic()
    {
        ReadingControlRow[] rows = [Row("sensor.linkQuality", "Link quality", "120", null)];

        SensorReadoutProjection.From(rows, ViewMode.Basic).Should().Be(SensorReadout.Empty);
        SensorReadoutProjection.From(rows, ViewMode.Advanced).HeroValue.Should().Be("120");
    }

    [Fact]
    public void A_battery_and_link_quality_with_no_measurement_lead_with_the_battery_in_Basic()
    {
        ReadingControlRow[] rows =
        [
            Row("sensor.linkQuality", "Link quality", "120", null),
            Row("sensor.batteryLevel", "Battery level", "93 %", "percent"),
        ];

        SensorReadoutProjection.From(rows, ViewMode.Basic).HeroValue.Should().Be("93");
    }

    [Fact]
    public void A_battery_that_is_the_only_reading_still_leads()
    {
        var readout = SensorReadoutProjection.From([Row("sensor.batteryLevel", "Battery level", "93 %", "percent")]);

        readout.HeroValue.Should().Be("93");
        readout.Meta.Should().BeEmpty();
    }

    [Fact]
    public void An_unreported_battery_adds_no_quiet_line()
    {
        var readout = SensorReadoutProjection.From([
            Row("sensor.temperature", "Temperature", "21.4 °C", "celsius"),
            Row("sensor.batteryLevel", "Battery level", CanonicalValueFormatter.Missing, "percent"),
        ]);

        readout.Meta.Should().BeEmpty();
    }

    [Theory]
    [InlineData("8 %", SoilMoistureLevel.Dry)]
    [InlineData("34 %", SoilMoistureLevel.Low)]
    [InlineData("55 %", SoilMoistureLevel.Ok)]
    [InlineData("100 %", SoilMoistureLevel.Wet)]
    public void The_hero_carries_the_watering_band(string display, SoilMoistureLevel expected)
    {
        SensorReadoutProjection.From(Probe(display)).HeroMoisture.Should().Be(expected);
    }

    [Fact]
    public void A_thermometer_keeps_temperature_as_its_hero_and_carries_no_band()
    {
        var readout = SensorReadoutProjection.From([
            Row("sensor.temperature", "Temperature", "21.4 °C", "celsius"),
            Row("sensor.humidity", "Humidity", "48 %", "percent"),
        ]);

        readout.HeroValue.Should().Be("21.4");
        readout.HeroMoisture.Should().BeNull();
    }

    [Fact]
    public void An_unreported_soil_reading_leads_but_claims_no_band_it_cannot_justify()
    {
        var readout = SensorReadoutProjection.From([
            Row("sensor.temperature", "Temperature", "16.3 °C", "celsius"),
            Row(SoilMoisture.CapabilityKey, "Soil moisture", CanonicalValueFormatter.Missing, "percent"),
        ]);

        readout.HeroMoisture.Should().BeNull();
    }

    [Fact]
    public void A_raw_voltage_reading_is_still_never_shown()
    {
        var readout = SensorReadoutProjection.From([
            Row("sensor.voltage", "Voltage", "3.1 V", "volt"),
            Row("sensor.temperature", "Temperature", "21.4 °C", "celsius"),
        ]);

        readout.HeroValue.Should().Be("21.4");
        readout.Cells.Should().BeEmpty();
    }

    [Fact]
    public void No_readings_at_all_projects_the_placeholder_rather_than_throwing()
    {
        var readout = SensorReadoutProjection.From([]);

        readout.HeroValue.Should().Be(CanonicalValueFormatter.Missing);
        readout.Cells.Should().BeEmpty();
        readout.HeroMoisture.Should().BeNull();
    }
}
