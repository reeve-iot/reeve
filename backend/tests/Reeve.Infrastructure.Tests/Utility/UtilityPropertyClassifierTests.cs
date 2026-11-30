using AwesomeAssertions;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityPropertyClassifierTests
{
    [Theory]
    [InlineData("outlet.power.energy", "watt_hour")]
    [InlineData("sensor.energy", "watt_hour")]
    [InlineData("energy", "kWh")]
    [InlineData("energy_import", "Wh")]
    public void Classify_EnergyUnit_MatchesElectricityAndHeatAsCumulativeCounter(string key, string unit)
    {
        var result = UtilityPropertyClassifier.Classify(key, unit);

        result.MatchingUtilityTypes.Should().BeEquivalentTo("Electricity", "Heat");
        result.SuggestedMeasurementKind.Should().Be("CumulativeCounter");
    }

    [Theory]
    [InlineData("outlet.power.power", "watt")]
    [InlineData("sensor.power", "watt")]
    [InlineData("power", "W")]
    public void Classify_PowerUnit_MatchesElectricityAsInstantaneousPower(string key, string unit)
    {
        var result = UtilityPropertyClassifier.Classify(key, unit);

        result.MatchingUtilityTypes.Should().Contain("Electricity");
        result.SuggestedMeasurementKind.Should().Be("InstantaneousPower");
    }

    [Theory]
    [InlineData("water_consumed", "m3")]
    [InlineData("volume", "m³")]
    [InlineData("consumption", "L")]
    [InlineData("gas_consumed", "liter")]
    public void Classify_VolumeUnit_MatchesWaterGasAndSewage(string key, string unit)
    {
        var result = UtilityPropertyClassifier.Classify(key, unit);

        result.MatchingUtilityTypes.Should().BeEquivalentTo("Water", "Gas", "Sewage");
        result.SuggestedMeasurementKind.Should().Be("CumulativeCounter");
    }

    [Theory]
    [InlineData("battery", "percent")]
    [InlineData("temperature", "celsius")]
    [InlineData("humidity", "percent")]
    [InlineData("linkquality", "lqi")]
    [InlineData("outlet.power.voltage", "volt")]
    [InlineData("outlet.power.current", "ampere")]
    [InlineData("gasdetector.gasConcentration", "ppm")]
    [InlineData("sensor.pm25", "microgram_per_cubic_meter")]
    [InlineData("illuminance", "lux")]
    [InlineData("pressure", "hectopascal")]
    public void Classify_NonUtilityUnit_MatchesNothing(string key, string unit)
    {
        var result = UtilityPropertyClassifier.Classify(key, unit);

        result.MatchingUtilityTypes.Should().BeEmpty();
        result.SuggestedMeasurementKind.Should().BeNull();
    }

    [Theory]
    [InlineData("water_consumed", "Water")]
    [InlineData("hot_water_total", "Water")]
    [InlineData("gas_consumed", "Gas")]
    [InlineData("sewage_volume", "Sewage")]
    [InlineData("heat_consumed", "Heat")]
    [InlineData("energy_total", "Electricity")]
    public void Classify_NoUnit_FallsBackToKeyHint(string key, string expectedType)
    {
        var result = UtilityPropertyClassifier.Classify(key, unit: null);

        result.MatchingUtilityTypes.Should().Contain(expectedType);
    }

    [Theory]
    [InlineData("power_factor")]
    [InlineData("water_leak_count")]
    [InlineData("gas_alarm_state")]
    public void Classify_NoUnit_AntiHintKeyMatchesNothing(string key)
    {
        var result = UtilityPropertyClassifier.Classify(key, unit: null);

        result.MatchingUtilityTypes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("waterheater.isOn")]
    [InlineData("waterheater.awayMode")]
    [InlineData("waterheater.mode")]
    [InlineData("waterheater.currentTemperature")]
    public void Classify_WaterHeaterCapability_IsNotAWaterMeter(string key)
    {
        UtilityPropertyClassifier.Classify(key, unit: null).MatchingUtilityTypes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("wastewater_volume")]
    [InlineData("sewage_total")]
    public void Classify_WastewaterKey_PrefersSewageOverWater(string key)
    {
        UtilityPropertyClassifier.Classify(key, unit: null).MatchingUtilityTypes
            .Should().BeEquivalentTo("Sewage");
    }

    [Fact]
    public void Classify_NoUnitGenericMeterKey_MatchesEveryUtilityTypeSoItStaysSelectable()
    {
        var result = UtilityPropertyClassifier.Classify("meter_reading", unit: null);

        result.MatchingUtilityTypes.Should().BeEquivalentTo("Electricity", "Gas", "Water", "Sewage", "Heat");
        result.SuggestedMeasurementKind.Should().BeNull();
    }

    [Fact]
    public void Classify_UnknownUnitAndUnknownKey_MatchesNothing()
    {
        var result = UtilityPropertyClassifier.Classify("wobble_index", "wobbles");

        result.MatchingUtilityTypes.Should().BeEmpty();
    }

    [Fact]
    public void Classify_UnitCasingAndWhitespace_IsIgnored()
    {
        var result = UtilityPropertyClassifier.Classify("energy", "  KWH ");

        result.MatchingUtilityTypes.Should().Contain("Electricity");
    }

    [Fact]
    public void Classify_EveryMatchingTypeIsAKnownUtilityTypeName()
    {
        var known = Enum.GetNames<Reeve.Domain.Entities.UtilityType>();

        foreach (var (key, unit) in new[]
                 {
                     ("energy", "kWh"), ("power", "W"), ("water_consumed", "m3"),
                     ("meter_reading", (string?)null), ("heat_consumed", null),
                 })
        {
            UtilityPropertyClassifier.Classify(key, unit).MatchingUtilityTypes
                .Should().BeSubsetOf(known, "the frontend filters by exact utility-type name");
        }
    }
}
