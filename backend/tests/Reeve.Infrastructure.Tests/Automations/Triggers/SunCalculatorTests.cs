using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public class SunCalculatorTests
{
    private static DateTimeOffset NoonUtc(int year, int month, int day) =>
        new(year, month, day, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PolarWinter_North_NeverRises_BothMaxValue()
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 12, 21), latitude: 80.0, longitude: 0.0);

        sunrise.Should().Be(DateTimeOffset.MaxValue);
        sunset.Should().Be(DateTimeOffset.MaxValue);
    }

    [Fact]
    public void PolarSummer_South_DecemberSolstice_NeverSets_BothMinValue()
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 12, 21), latitude: -80.0, longitude: 0.0);

        sunrise.Should().Be(DateTimeOffset.MinValue);
        sunset.Should().Be(DateTimeOffset.MinValue);
    }

    [Fact]
    public void PolarSummer_North_JuneSolstice_NeverSets_BothMinValue()
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 6, 21), latitude: 80.0, longitude: 0.0);

        sunrise.Should().Be(DateTimeOffset.MinValue);
        sunset.Should().Be(DateTimeOffset.MinValue);
    }

    [Fact]
    public void PolarWinter_South_JuneSolstice_NeverRises_BothMaxValue()
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 6, 21), latitude: -80.0, longitude: 0.0);

        sunrise.Should().Be(DateTimeOffset.MaxValue);
        sunset.Should().Be(DateTimeOffset.MaxValue);
    }

    [Theory]
    [InlineData(2026, 3, 20)]
    [InlineData(2026, 6, 21)]
    [InlineData(2026, 9, 22)]
    [InlineData(2026, 12, 21)]
    public void Equator_DayLength_IsApproximately12Hours(int year, int month, int day)
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(year, month, day), latitude: 0.0, longitude: 0.0);

        var dayLength = sunset - sunrise;
        dayLength.Should().BeCloseTo(TimeSpan.FromHours(12), TimeSpan.FromMinutes(20));
    }

    [Fact]
    public void LongitudeShift_15DegreesEast_ShiftsBothEventsEarlierBy60Minutes()
    {
        var date = NoonUtc(2026, 3, 20);
        const double lat = 30.0;

        var (sunriseA, sunsetA) = SunCalculator.Calculate(date, lat, longitude: 0.0);
        var (sunriseB, sunsetB) = SunCalculator.Calculate(date, lat, longitude: 15.0);

        sunriseA.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);
        sunriseB.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);

        var sunriseDelta = sunriseA - sunriseB;
        var sunsetDelta = sunsetA - sunsetB;

        sunriseDelta.Should().BeCloseTo(TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(2));
        sunsetDelta.Should().BeCloseTo(TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(2));
    }

    [Theory]
    [InlineData(2026, 3, 20, 51.5)]
    [InlineData(2026, 6, 21, 40.0)]
    [InlineData(2026, 12, 21, 40.0)]
    [InlineData(2026, 6, 21, -33.0)]
    public void NonPolar_SunsetAfterSunrise(int year, int month, int day, double lat)
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(year, month, day), lat, longitude: 0.0);

        sunrise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);
        sunset.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);
        sunset.Should().BeAfter(sunrise);
    }

    [Fact]
    public void Seasonal_60North_JuneDayLongerThanDecemberDay()
    {
        var (jrise, jset) = SunCalculator.Calculate(NoonUtc(2026, 6, 21), latitude: 60.0, longitude: 0.0);
        var (drise, dset) = SunCalculator.Calculate(NoonUtc(2026, 12, 21), latitude: 60.0, longitude: 0.0);

        jrise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);
        drise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);

        var juneLength = jset - jrise;
        var decLength = dset - drise;
        juneLength.Should().BeGreaterThan(decLength);
    }

    [Fact]
    public void Hemisphere_60South_DecemberDayLongerThanJuneDay()
    {
        var (jrise, jset) = SunCalculator.Calculate(NoonUtc(2026, 6, 21), latitude: -60.0, longitude: 0.0);
        var (drise, dset) = SunCalculator.Calculate(NoonUtc(2026, 12, 21), latitude: -60.0, longitude: 0.0);

        jrise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);
        drise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);

        var juneLength = jset - jrise;
        var decLength = dset - drise;
        decLength.Should().BeGreaterThan(juneLength);
    }

    [Fact]
    public void Latitude_HigherNorthLatitude_HasLongerSummerDay()
    {
        var (highRise, highSet) = SunCalculator.Calculate(NoonUtc(2026, 6, 21), latitude: 60.0, longitude: 0.0);
        var (lowRise, lowSet) = SunCalculator.Calculate(NoonUtc(2026, 6, 21), latitude: 30.0, longitude: 0.0);

        highRise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);
        lowRise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);

        var highLength = highSet - highRise;
        var lowLength = lowSet - lowRise;
        highLength.Should().BeGreaterThan(lowLength);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(40.0)]
    [InlineData(-40.0)]
    [InlineData(60.0)]
    public void Equinox_DayLength_IsApproximately12Hours_Everywhere(double lat)
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 3, 20), lat, longitude: 0.0);

        sunrise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);

        var dayLength = sunset - sunrise;
        dayLength.Should().BeCloseTo(TimeSpan.FromHours(12), TimeSpan.FromMinutes(25));
    }

    [Fact]
    public void RealAnchor_London_Equinox_SunriseNear0600Utc()
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 3, 20), latitude: 51.5, longitude: 0.0);

        sunrise.Should().NotBe(DateTimeOffset.MaxValue).And.NotBe(DateTimeOffset.MinValue);

        sunrise.UtcDateTime.TimeOfDay.Should().BeCloseTo(new TimeSpan(6, 0, 0), TimeSpan.FromMinutes(25));
        sunset.UtcDateTime.TimeOfDay.Should().BeCloseTo(new TimeSpan(18, 0, 0), TimeSpan.FromMinutes(25));
    }

    [Fact]
    public void RealEvent_IsReturnedInUtc()
    {
        var (sunrise, sunset) = SunCalculator.Calculate(NoonUtc(2026, 3, 20), latitude: 40.0, longitude: 0.0);

        sunrise.Offset.Should().Be(TimeSpan.Zero);
        sunset.Offset.Should().Be(TimeSpan.Zero);
    }
}
