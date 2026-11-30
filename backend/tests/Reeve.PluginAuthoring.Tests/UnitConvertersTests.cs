using AwesomeAssertions;
using Reeve.PluginAuthoring.Units;

namespace Reeve.PluginAuthoring.Tests;

public sealed class UnitConvertersTests
{
    [Theory]
    [InlineData(250, 4000)]
    [InlineData(500, 2000)]
    [InlineData(153, 6536)]
    public void MiredsToKelvin_converts_and_rounds(double mireds, int expectedKelvin)
    {
        UnitConverters.MiredsToKelvin(mireds).Should().Be(expectedKelvin);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MiredsToKelvin_throws_for_non_positive_mireds(double mireds)
    {
        var act = () => UnitConverters.MiredsToKelvin(mireds);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void KelvinToMireds_4000_kelvin_equals_250_mireds()
    {
        UnitConverters.KelvinToMireds(4000).Should().Be(250);
    }

    [Fact]
    public void KelvinToMireds_throws_for_zero_kelvin()
    {
        var act = () => UnitConverters.KelvinToMireds(0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void VendorBrightnessToPercent_254_equals_100_percent()
    {
        UnitConverters.VendorBrightnessToPercent(254).Should().Be(100);
    }

    [Fact]
    public void VendorBrightnessToPercent_0_equals_0_percent()
    {
        UnitConverters.VendorBrightnessToPercent(0).Should().Be(0);
    }

    [Fact]
    public void VendorBrightnessToPercent_127_is_approximately_50_percent()
    {
        UnitConverters.VendorBrightnessToPercent(127).Should().Be(50);
    }

    [Fact]
    public void VendorBrightnessToPercent_is_clamped_when_vendor_value_exceeds_max()
    {
        UnitConverters.VendorBrightnessToPercent(255, vendorMax: 254).Should().Be(100);
    }

    [Fact]
    public void VendorBrightnessToPercent_uses_custom_vendorMax_correctly()
    {
        UnitConverters.VendorBrightnessToPercent(50, vendorMax: 100).Should().Be(50);
    }

    [Fact]
    public void VendorBrightnessToPercent_throws_for_non_positive_vendorMax()
    {
        var act = () => UnitConverters.VendorBrightnessToPercent(100, vendorMax: 0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void PercentToVendorBrightness_100_percent_equals_254()
    {
        UnitConverters.PercentToVendorBrightness(100).Should().Be(254);
    }

    [Fact]
    public void PercentToVendorBrightness_0_percent_equals_0()
    {
        UnitConverters.PercentToVendorBrightness(0).Should().Be(0);
    }

    [Theory]
    [InlineData(32, 0)]
    [InlineData(212, 100)]
    [InlineData(68, 20)]
    [InlineData(-40, -40)]
    public void FahrenheitToCelsius_converts(double fahrenheit, double expectedCelsius)
    {
        UnitConverters.FahrenheitToCelsius(fahrenheit).Should().BeApproximately(expectedCelsius, precision: 1e-9);
    }

    [Fact]
    public void KilowattHoursToWattHours_5_kWh_equals_5000_watt_hours()
    {
        UnitConverters.KilowattHoursToWattHours(5).Should().Be(5000d);
    }

    [Fact]
    public void KilowattHoursToWattHours_preserves_fractional_precision()
    {
        UnitConverters.KilowattHoursToWattHours(0.001).Should().BeApproximately(1d, precision: 1e-9);
    }

    [Fact]
    public void WattHoursToKilowattHours_is_the_inverse()
    {
        UnitConverters.WattHoursToKilowattHours(5000).Should().Be(5d);
        UnitConverters.WattHoursToKilowattHours(1).Should().BeApproximately(0.001d, precision: 1e-9);
    }

    [Fact]
    public void KilowattsToWatts_1_point_5_kW_equals_1500_watts()
    {
        UnitConverters.KilowattsToWatts(1.5).Should().Be(1500d);
    }

    [Fact]
    public void WattsToKilowatts_is_the_inverse()
    {
        UnitConverters.WattsToKilowatts(1500).Should().Be(1.5d);
    }

    [Fact]
    public void MilliwattsToWatts_250_mW_equals_0_point_25_watts()
    {
        UnitConverters.MilliwattsToWatts(250).Should().BeApproximately(0.25d, precision: 1e-9);
    }

    [Fact]
    public void WattsToMilliwatts_is_the_inverse()
    {
        UnitConverters.WattsToMilliwatts(0.25).Should().BeApproximately(250d, precision: 1e-9);
    }

    [Fact]
    public void MillivoltsToVolts_2500_mV_equals_2_point_5_volts()
    {
        UnitConverters.MillivoltsToVolts(2500).Should().BeApproximately(2.5d, precision: 1e-9);
    }

    [Fact]
    public void VoltsToMillivolts_is_the_inverse()
    {
        UnitConverters.VoltsToMillivolts(2.5).Should().BeApproximately(2500d, precision: 1e-9);
    }

    [Fact]
    public void KilovoltsToVolts_0_point_23_kV_equals_230_volts()
    {
        UnitConverters.KilovoltsToVolts(0.23).Should().BeApproximately(230d, precision: 1e-9);
    }

    [Fact]
    public void MilliamperesToAmperes_430_mA_equals_0_point_43_amperes()
    {
        UnitConverters.MilliamperesToAmperes(430).Should().BeApproximately(0.43d, precision: 1e-9);
    }

    [Fact]
    public void AmperesToMilliamperes_is_the_inverse()
    {
        UnitConverters.AmperesToMilliamperes(0.43).Should().BeApproximately(430d, precision: 1e-9);
    }

    [Theory]
    [InlineData(50.0, 50.0)]
    [InlineData(-10.0, 0.0)]
    [InlineData(150.0, 100.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(100.0, 100.0)]
    public void Clamp_limits_the_value_to_the_range(double value, double expected)
    {
        UnitConverters.Clamp(value, 0.0, 100.0).Should().Be(expected);
    }

    [Fact]
    public void Clamp_throws_when_min_exceeds_max()
    {
        var act = () => UnitConverters.Clamp(50.0, 100.0, 0.0);
        act.Should().Throw<ArgumentException>(
            because: "min > max is a programming error that must be caught at the call site");
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(110, 100)]
    public void ClampInt_limits_the_value_to_the_range(int value, int expected)
    {
        UnitConverters.ClampInt(value, 0, 100).Should().Be(expected);
    }

    [Fact]
    public void ClampInt_throws_when_min_exceeds_max()
    {
        var act = () => UnitConverters.ClampInt(50, 100, 0);
        act.Should().Throw<ArgumentException>();
    }
}
