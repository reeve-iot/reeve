using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Units;

namespace Reeve.PluginAuthoring.Tests.Building;

public sealed class SensorDeviceBuilderTests
{
    private static readonly Guid _deviceId = Guid.Parse("77777777-2222-3333-4444-555555555555");
    private const string SourceId = "sensor-source";
    private const string FriendlyName = "Rack UPS";

    private static SensorDeviceBuilder EveryReading() =>
        CanonicalDeviceBuilder.Sensor(_deviceId, SourceId, FriendlyName)
            .WithTemperature(1).WithHumidity(2).WithIlluminance(3).WithPressure(4)
            .WithMotionDetected(true).WithBattery(levelPercent: 5, low: false).WithLinkQuality(6)
            .WithContactOpen(true)
            .WithCo2(7).WithVoc(8).WithPm1(9).WithPm25(10).WithPm10(11).WithFormaldehyde(12).WithAirQualityIndex(13)
            .WithSoilMoisture(14).WithNoise(15).WithUvIndex(16)
            .WithPower(watts: 17, wattHours: 18, volts: 19, amperes: 20)
            .WithOccupancyDetected(false).WithPresenceDetected(true).WithLeakDetected(false)
            .WithVibrationDetected(true).WithTamperDetected(false).WithGasDetected(true)
            .WithFlow(21).WithCarbonMonoxide(22).WithNitrogenDioxide(23).WithOzone(24).WithRadon(25);

    [Fact]
    public void Every_reading_lands_in_its_own_member()
    {
        var expected = new SensorDevice(_deviceId, SourceId, FriendlyName, Online: true, LastUpdateUtc: null,
            Temperature: 1, Humidity: 2, Illuminance: 3, Pressure: 4,
            MotionDetected: true, BatteryLevel: 5, BatteryLow: false, LinkQuality: 6,
            ContactOpen: true,
            Co2: 7, Voc: 8, Pm1: 9, Pm25: 10, Pm10: 11, Formaldehyde: 12, AirQualityIndex: 13,
            SoilMoisture: 14, Noise: 15, UvIndex: 16,
            Power: 17, Energy: 18, Voltage: 19, Current: 20,
            OccupancyDetected: false, PresenceDetected: true, LeakDetected: false,
            VibrationDetected: true, TamperDetected: false, GasDetected: true)
        {
            Flow = 21, CarbonMonoxide = 22, NitrogenDioxide = 23, Ozone = 24, Radon = 25,
        };

        EveryReading().Build().Should().Be(expected);
    }

    [Fact]
    public void Every_reading_the_record_declares_is_reachable_through_the_builder()
    {
        var sensor = EveryReading().Build();

        var unreachable = typeof(SensorDevice)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(p => p.Name != nameof(SensorDevice.UnmappedProperties) && p.GetValue(sensor) is null)
            .Select(p => p.Name);

        unreachable.Should().BeEmpty();
    }

    [Fact]
    public void Build_is_an_online_canonical_sensor_with_no_readings_when_nothing_is_set()
    {
        var sensor = CanonicalDeviceBuilder.Sensor(_deviceId, SourceId, FriendlyName).Build();

        sensor.Should().BeEquivalentTo(new SensorDevice(_deviceId, SourceId, FriendlyName, Online: true, LastUpdateUtc: null));
        sensor.Type.Should().Be(DeviceType.Sensor);
    }

    [Fact]
    public void Partial_power_and_battery_readings_leave_the_rest_absent()
    {
        var sensor = CanonicalDeviceBuilder.Sensor(_deviceId, SourceId, FriendlyName)
            .WithPower(watts: 120, volts: 230)
            .WithBattery(low: true)
            .Build();

        sensor.Power.Should().Be(120);
        sensor.Voltage.Should().Be(230);
        sensor.Energy.Should().BeNull();
        sensor.Current.Should().BeNull();
        sensor.BatteryLow.Should().Be(true);
        sensor.BatteryLevel.Should().BeNull();
    }

    [Fact]
    public void Vendor_units_reach_the_sensor_in_canonical_units_through_the_power_converters()
    {
        var sensor = CanonicalDeviceBuilder.Sensor(_deviceId, SourceId, FriendlyName)
            .WithPower(
                watts: PowerMetricConverters.PowerToWatts(0.45, "kW"),
                volts: PowerMetricConverters.VoltageToVolts(230_000, "mV"),
                amperes: PowerMetricConverters.CurrentToAmperes(1_950, "mA"))
            .Build();

        sensor.Power.Should().Be(450);
        sensor.Voltage.Should().Be(230);
        sensor.Current.Should().Be(1.95);
    }

    [Fact]
    public void Identity_online_timestamp_and_unmapped_properties_carry_through()
    {
        var updated = new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
        var status = new CanonicalUnmappedProperty("ups.status", UnmappedPropertyValueType.String, "OL CHRG");
        var model = new CanonicalUnmappedProperty("ups.model", UnmappedPropertyValueType.String, "Back-UPS");

        var sensor = CanonicalDeviceBuilder.Sensor(_deviceId, SourceId, FriendlyName)
            .Offline()
            .LastUpdated(updated)
            .AddUnmapped(status)
            .AddUnmapped([model])
            .Build();

        sensor.Id.Should().Be(_deviceId);
        sensor.SourceId.Should().Be(SourceId);
        sensor.FriendlyName.Should().Be(FriendlyName);
        sensor.Online.Should().BeFalse();
        sensor.LastUpdateUtc.Should().Be(updated);
        sensor.UnmappedProperties.Should().Equal(status, model);
    }
}
