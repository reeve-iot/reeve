using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class SoilMoistureBandTests
{
    [Theory]
    [InlineData(0, SoilMoistureLevel.Dry)]
    [InlineData(19.9, SoilMoistureLevel.Dry)]
    [InlineData(20, SoilMoistureLevel.Low)]
    [InlineData(39.9, SoilMoistureLevel.Low)]
    [InlineData(40, SoilMoistureLevel.Ok)]
    [InlineData(80, SoilMoistureLevel.Ok)]
    [InlineData(80.1, SoilMoistureLevel.Wet)]
    [InlineData(100, SoilMoistureLevel.Wet)]
    public void Bands_break_at_twenty_forty_and_eighty_percent(double percent, SoilMoistureLevel expected)
    {
        SoilMoisture.Classify(percent).Should().Be(expected);
    }

    [Theory]
    [InlineData(-5, SoilMoistureLevel.Dry)]
    [InlineData(140, SoilMoistureLevel.Wet)]
    public void An_out_of_range_reading_saturates_rather_than_falling_through(double percent, SoilMoistureLevel expected)
    {
        SoilMoisture.Classify(percent).Should().Be(expected);
    }

    [Theory]
    [InlineData("sensor.soilMoisture", true)]
    [InlineData("SENSOR.SOILMOISTURE", true)]
    [InlineData("sensor.humidity", false)]
    [InlineData("sensor.temperature", false)]
    public void The_key_test_is_case_insensitive_and_does_not_catch_air_humidity(string key, bool expected)
    {
        SoilMoisture.IsSoilMoisture(key).Should().Be(expected);
    }
}
