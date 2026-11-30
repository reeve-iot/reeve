using AwesomeAssertions;
using Reeve.PluginAuthoring.Units;

namespace Reeve.PluginAuthoring.Tests;

public sealed class PowerMetricConvertersTests
{
    [Theory]
    [InlineData("W", 85.5, 85.5)]
    [InlineData("w", 85.5, 85.5)]
    [InlineData("kW", 1.5, 1500)]
    [InlineData("kw", 1.5, 1500)]
    [InlineData("mW", 250, 0.25)]
    [InlineData(" kW ", 2.0, 2000)]
    public void PowerToWatts_uses_declared_unit(string vendorUnit, double value, double expectedWatts)
    {
        PowerMetricConverters.PowerToWatts(value, vendorUnit)
            .Should().BeApproximately(expectedWatts, 1e-9,
                $"a power reading of {value} declared \"{vendorUnit}\" must surface as {expectedWatts} watt");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("foo")]
    public void PowerToWatts_unknown_or_absent_unit_passes_through(string? vendorUnit)
    {
        PowerMetricConverters.PowerToWatts(42.0, vendorUnit)
            .Should().Be(42.0, "an unknown/absent power unit must pass through unchanged, not be rescaled");
    }

    [Fact]
    public void PowerToWatts_null_value_stays_null()
    {
        PowerMetricConverters.PowerToWatts(null, "kW").Should().BeNull();
    }

    [Theory]
    [InlineData("Wh", 120.0, 120.0)]
    [InlineData("wh", 120.0, 120.0)]
    [InlineData("kWh", 0.12, 120.0)]
    [InlineData("kWh", 5, 5000)]
    [InlineData("kWh", 0.001, 1)]
    [InlineData("MWh", 1.5, 1_500_000)]
    [InlineData("mWh", 250, 0.25)]
    public void EnergyToWattHours_uses_declared_unit(string vendorUnit, double value, double expectedWattHours)
    {
        PowerMetricConverters.EnergyToWattHours(value, vendorUnit)
            .Should().BeApproximately(expectedWattHours, 1e-9,
                $"an energy reading of {value} declared \"{vendorUnit}\" must surface as {expectedWattHours} watt_hour");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("joule")]
    public void EnergyToWattHours_unknown_or_absent_unit_passes_through(string? vendorUnit)
    {
        PowerMetricConverters.EnergyToWattHours(7.0, vendorUnit)
            .Should().Be(7.0, "an unknown/absent energy unit must pass through unchanged, not be rescaled");
    }

    [Fact]
    public void EnergyToWattHours_null_value_stays_null()
    {
        PowerMetricConverters.EnergyToWattHours(null, "kWh").Should().BeNull();
    }

    [Fact]
    public void EnergyToWattHours_distinguishes_mega_from_milli_by_case()
    {
        PowerMetricConverters.EnergyToWattHours(1, "MWh").Should().Be(1_000_000d, "uppercase M is mega (×1e6)");
        PowerMetricConverters.EnergyToWattHours(1000, "mWh").Should().Be(1d, "lowercase m is milli (÷1e3)");
    }

    [Theory]
    [InlineData("V", 230.0, 230.0)]
    [InlineData("v", 230.0, 230.0)]
    [InlineData("mV", 2500, 2.5)]
    [InlineData("mv", 2900, 2.9)]
    [InlineData("kV", 0.23, 230.0)]
    [InlineData(" mV ", 3000, 3.0)]
    public void VoltageToVolts_uses_declared_unit(string vendorUnit, double value, double expectedVolts)
    {
        PowerMetricConverters.VoltageToVolts(value, vendorUnit)
            .Should().BeApproximately(expectedVolts, 1e-9,
                $"a voltage reading of {value} declared \"{vendorUnit}\" must surface as {expectedVolts} volt");
    }

    [Fact]
    public void VoltageToVolts_rescales_the_battery_reading_that_read_as_2500_volts()
    {
        PowerMetricConverters.VoltageToVolts(2500, "mV")
            .Should().Be(2.5, "a millivolt battery reading must not surface as thousands of volts");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("foo")]
    public void VoltageToVolts_unknown_or_absent_unit_passes_through(string? vendorUnit)
    {
        PowerMetricConverters.VoltageToVolts(230.0, vendorUnit)
            .Should().Be(230.0, "an unknown/absent voltage unit must pass through unchanged, not be rescaled");
    }

    [Fact]
    public void VoltageToVolts_null_value_stays_null()
    {
        PowerMetricConverters.VoltageToVolts(null, "mV").Should().BeNull();
    }

    [Theory]
    [InlineData("A", 0.43, 0.43)]
    [InlineData("a", 0.43, 0.43)]
    [InlineData("mA", 430, 0.43)]
    [InlineData(" mA ", 1500, 1.5)]
    public void CurrentToAmperes_uses_declared_unit(string vendorUnit, double value, double expectedAmperes)
    {
        PowerMetricConverters.CurrentToAmperes(value, vendorUnit)
            .Should().BeApproximately(expectedAmperes, 1e-9,
                $"a current reading of {value} declared \"{vendorUnit}\" must surface as {expectedAmperes} ampere");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("foo")]
    public void CurrentToAmperes_unknown_or_absent_unit_passes_through(string? vendorUnit)
    {
        PowerMetricConverters.CurrentToAmperes(1.25, vendorUnit)
            .Should().Be(1.25, "an unknown/absent current unit must pass through unchanged, not be rescaled");
    }

    [Fact]
    public void CurrentToAmperes_null_value_stays_null()
    {
        PowerMetricConverters.CurrentToAmperes(null, "mA").Should().BeNull();
    }
}
