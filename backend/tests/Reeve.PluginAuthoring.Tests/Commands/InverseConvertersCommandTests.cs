using AwesomeAssertions;
using Reeve.PluginAuthoring.Units;

namespace Reeve.PluginAuthoring.Tests.Commands;

public sealed class InverseConvertersCommandTests
{
    [Fact]
    public void PercentToVendorBrightness_50_percent_yields_approximately_127()
    {
        var result = UnitConverters.PercentToVendorBrightness(50.0);

        result.Should().Be(127, "50 % of the 0–254 scale is 127");
    }

    [Fact]
    public void PercentToVendorBrightness_100_percent_yields_254()
    {
        var result = UnitConverters.PercentToVendorBrightness(100.0);

        result.Should().Be(254, "100 % of the 0–254 scale is the full vendor max 254");
    }

    [Fact]
    public void PercentToVendorBrightness_0_percent_yields_0()
    {
        var result = UnitConverters.PercentToVendorBrightness(0.0);

        result.Should().Be(0, "0 % brightness maps to 0 on the vendor scale");
    }

    [Fact]
    public void PercentToVendorBrightness_clamps_above_100_to_vendorMax()
    {
        var result = UnitConverters.PercentToVendorBrightness(105.0);

        result.Should().Be(254, "brightness above 100 % must be clamped to the vendor max, not overflow");
    }

    [Fact]
    public void PercentToVendorBrightness_clamps_below_0_to_0()
    {
        var result = UnitConverters.PercentToVendorBrightness(-10.0);

        result.Should().Be(0, "negative brightness must be clamped to 0, not produce a negative vendor value");
    }

    [Fact]
    public void KelvinToMireds_4000K_yields_250()
    {
        var result = UnitConverters.KelvinToMireds(4000.0);

        result.Should().Be(250, "4000 K colour temperature corresponds to exactly 250 mireds");
    }

    [Fact]
    public void KelvinToMireds_2000K_yields_500()
    {
        var result = UnitConverters.KelvinToMireds(2000.0);

        result.Should().Be(500, "2000 K corresponds to 500 mireds (warm white)");
    }

    [Fact]
    public void KelvinToMireds_6500K_yields_154()
    {
        var result = UnitConverters.KelvinToMireds(6500.0);

        result.Should().Be(154, "6500 K (daylight) rounds to 154 mireds");
    }

    [Fact]
    public void KelvinToMireds_throws_for_zero_kelvin()
    {
        var act = () => UnitConverters.KelvinToMireds(0.0);

        act.Should().Throw<ArgumentOutOfRangeException>(
            "zero kelvin would cause division by zero; the converter must reject it");
    }

    [Fact]
    public void CelsiusToFahrenheit_0_degrees_yields_32()
    {
        var result = UnitConverters.CelsiusToFahrenheit(0.0);

        result.Should().Be(32.0, "0 °C = 32 °F (the ice point)");
    }

    [Fact]
    public void CelsiusToFahrenheit_100_degrees_yields_212()
    {
        var result = UnitConverters.CelsiusToFahrenheit(100.0);

        result.Should().Be(212.0, "100 °C = 212 °F (the boiling point)");
    }

    [Fact]
    public void CelsiusToFahrenheit_minus_40_yields_minus_40()
    {
        var result = UnitConverters.CelsiusToFahrenheit(-40.0);

        result.Should().Be(-40.0, "−40 °C = −40 °F (the only equal-value point)");
    }

    [Fact]
    public void CelsiusToFahrenheit_21_degrees_yields_correct_value()
    {
        var result = UnitConverters.CelsiusToFahrenheit(21.0);

        result.Should().BeApproximately(69.8, precision: 0.01);
    }
}
