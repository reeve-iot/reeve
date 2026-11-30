using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CanonicalValueFormatterRoundingTests
{
    private const string Nb = " ";

    [Theory]
    [InlineData(21.62, "celsius", "21.6" + Nb + "°C")]
    [InlineData(21.0, "celsius", "21" + Nb + "°C")]
    [InlineData(21.65, "celsius", "21.7" + Nb + "°C")]
    [InlineData(-0.04, "celsius", "0" + Nb + "°C")]
    [InlineData(-1e-30, "celsius", "0" + Nb + "°C")]
    [InlineData(-3.25, "celsius", "-3.3" + Nb + "°C")]
    [InlineData(70.7, "fahrenheit", "70.7" + Nb + "°F")]
    [InlineData(26.88, "percent", "27" + Nb + "%")]
    [InlineData(40.5, "percent", "41" + Nb + "%")]
    [InlineData(100, "percent_relative_humidity", "100" + Nb + "%")]
    [InlineData(-170.4, "degree", "-170°")]
    [InlineData(275.5, "degree", "276°")]
    [InlineData(249.6, "watt", "250" + Nb + "W")]
    [InlineData(0.43, "watt", "0.4" + Nb + "W")]
    [InlineData(1234.5, "watt", "1,235" + Nb + "W")]
    [InlineData(1.005, "kilowatt_hour", "1.01" + Nb + "kWh")]
    [InlineData(12.3456, "kilowatt_hour", "12.35" + Nb + "kWh")]
    [InlineData(1234.4, "lux", "1,234" + Nb + "lx")]
    [InlineData(4.26, "lux", "4.3" + Nb + "lx")]
    [InlineData(2.6, "volt", "2.6" + Nb + "V")]
    [InlineData(230.4, "volt", "230.4" + Nb + "V")]
    [InlineData(0.0444, "ampere", "0.044" + Nb + "A")]
    [InlineData(2.356, "ampere", "2.36" + Nb + "A")]
    [InlineData(1013.4, "hectopascal", "1,013" + Nb + "hPa")]
    [InlineData(412.7, "parts_per_million", "413" + Nb + "ppm")]
    [InlineData(3.14159, "index", "3.1")]
    [InlineData(3.14159, "unmapped_unit", "3.14" + Nb + "unmapped_unit")]
    [InlineData(3.14159, null, "3.14")]
    public void The_digits_follow_the_unit(double value, string? unit, string expected) =>
        CanonicalValueFormatter.Number(value, unit).Should().Be(expected);

    [Fact]
    public void A_unit_given_as_its_symbol_rounds_like_its_token()
    {
        CanonicalValueFormatter.Number(21.62, "°C").Should().Be("21.6" + Nb + "°C");
        CanonicalValueFormatter.Number(26.88, "%").Should().Be("27" + Nb + "%");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_value_that_is_not_a_number_is_the_dash(double value) =>
        CanonicalValueFormatter.Number(value, "celsius").Should().Be(CanonicalValueFormatter.Missing);

    [Theory]
    [InlineData("pl-PL", "21,6" + Nb + "°C")]
    [InlineData("en-US", "21.6" + Nb + "°C")]
    [InlineData("de-DE", "21,6" + Nb + "°C")]
    public void The_decimal_separator_is_the_phones(string culture, string expected) =>
        TestCulture.With(culture, () => CanonicalValueFormatter.Number(21.62, "celsius")).Should().Be(expected);

    [Fact]
    public void Grouping_follows_the_culture_too()
    {
        TestCulture.With("en-US", () => CanonicalValueFormatter.Number(1234.4, "lux")).Should().Be("1,234" + Nb + "lx");
        TestCulture.With("de-DE", () => CanonicalValueFormatter.Number(1234.4, "lux")).Should().Be("1.234" + Nb + "lx");
    }
}
