using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class SensorReadingPriorityTests
{
    private static CapabilityAvailability Number(string key) =>
        new(key, CapabilityKind.Number, Controllable: false, key, Unit: "percent");

    private static CapabilityAvailability Toggle(string key) =>
        new(key, CapabilityKind.Toggle, Controllable: false, key);

    private static string[] Ordered(params string[] keys) =>
        SensorReadingPriority.Order(keys.Select(Number).ToArray()).Select(c => c.Key).ToArray();

    [Fact]
    public void Soil_moisture_leads_the_readings_of_a_plant_probe()
    {
        var ordered = Ordered(
            "sensor.temperature", "sensor.humidity", "sensor.illuminance", "sensor.batteryLevel", "sensor.soilMoisture");

        ordered[0].Should().Be("sensor.soilMoisture");
    }

    [Fact]
    public void A_plain_thermometer_still_leads_with_temperature()
    {
        Ordered("sensor.temperature", "sensor.humidity")[0].Should().Be("sensor.temperature");
    }

    [Fact]
    public void An_air_quality_meter_leads_with_co2_rather_than_its_side_temperature()
    {
        Ordered("sensor.temperature", "sensor.humidity", "sensor.co2")[0].Should().Be("sensor.co2");
    }

    [Fact]
    public void Diagnostics_sink_below_every_measurement_so_they_never_displace_one()
    {
        var ordered = Ordered(
            "sensor.batteryLevel", "sensor.linkQuality", "sensor.illuminance", "sensor.temperature");

        ordered.Should().Equal("sensor.temperature", "sensor.illuminance", "sensor.batteryLevel", "sensor.linkQuality");
    }

    [Fact]
    public void An_unranked_measurement_outranks_diagnostics_but_yields_to_a_ranked_one()
    {
        var ordered = Ordered("sensor.batteryLevel", "vendor.somethingNew", "sensor.temperature");

        ordered.Should().Equal("sensor.temperature", "vendor.somethingNew", "sensor.batteryLevel");
    }

    [Fact]
    public void Equal_rank_keeps_the_descriptor_order_so_the_projection_stays_deterministic()
    {
        Ordered("vendor.alpha", "vendor.beta", "vendor.gamma")
            .Should().Equal("vendor.alpha", "vendor.beta", "vendor.gamma");
    }

    [Fact]
    public void Ranking_reads_the_leaf_so_a_non_sensor_namespace_ranks_the_same()
    {
        Ordered("climate.batteryLevel", "climate.currentTemperature")[0].Should().Be("climate.currentTemperature");
    }

    [Fact]
    public void A_battery_low_flag_is_a_diagnostic_too()
    {
        var ordered = SensorReadingPriority
            .Order([Toggle("sensor.batteryLow"), Number("sensor.soilMoisture")])
            .Select(c => c.Key)
            .ToArray();

        ordered.Should().Equal("sensor.soilMoisture", "sensor.batteryLow");
    }
}
