using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CanonicalValueFormatterEnergyScaleTests
{
    [Theory]
    [InlineData(0d, "0 Wh")]
    [InlineData(1d, "1 Wh")]
    [InlineData(940.4d, "940 Wh")]
    [InlineData(999d, "999 Wh")]
    public void An_energy_reading_below_a_kilowatt_hour_stays_in_watt_hours(double value, string expected)
        => CanonicalValueFormatter.Number(value, "watt_hour").Should().Be(expected);

    [Theory]
    [InlineData(1000d, "1 kWh")]
    [InlineData(999.6d, "1 kWh")]
    [InlineData(1500d, "1.5 kWh")]
    [InlineData(1127140d, "1,127.14 kWh")]
    public void An_energy_reading_of_a_kilowatt_hour_or_more_is_scaled(double value, string expected)
        => CanonicalValueFormatter.Number(value, "watt_hour").Should().Be(expected);

    [Fact]
    public void A_negative_energy_reading_is_scaled_on_its_magnitude_not_silently_dropped()
    {
        CanonicalValueFormatter.Number(-2000d, "watt_hour").Should().Be("-2 kWh");
    }

    [Theory]
    [InlineData(99d, "watt", "99 W")]
    [InlineData(1500d, "watt", "1,500 W")]
    [InlineData(237d, "volt", "237 V")]
    [InlineData(0.53d, "ampere", "0.53 A")]
    [InlineData(2500d, "percent", "2,500 %")]
    [InlineData(1127140d, "kilowatt_hour", "1,127,140 kWh")]
    public void No_other_unit_is_rescaled(double value, string unit, string expected)
        => CanonicalValueFormatter.Number(value, unit).Should().Be(expected);
}
