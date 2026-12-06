using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Household.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public class SunTriggerTests
{
    private readonly HomeConfigProvider _homeConfig = new();

    [Fact]
    public void SunCalculator_ShouldCalculateReasonableTimes()
    {
        var date = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);
        var lat = 52.2297;
        var lon = 21.0122;

        var (sunrise, sunset) = SunCalculator.Calculate(date, lat, lon);

        sunrise.Should().BeAfter(date);
        sunset.Should().BeAfter(sunrise);

        sunrise.TimeOfDay.Should().BeCloseTo(new TimeSpan(2, 15, 0), TimeSpan.FromMinutes(30));
        sunset.TimeOfDay.Should().BeCloseTo(new TimeSpan(19, 0, 0), TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void ResolveActiveCoordinates_ReturnsHomeCoordinates_WhenConfigured()
    {
        _homeConfig.Install(HomeAt(52.2297, 21.0122));

        var coords = CreateSut().ResolveActiveCoordinates();

        coords.Should().NotBeNull();
        coords!.Value.Latitude.Should().BeApproximately(52.2297, 1e-6);
        coords.Value.Longitude.Should().BeApproximately(21.0122, 1e-6);
    }

    [Fact]
    public void ResolveActiveCoordinates_ReturnsNull_WhenTheHomeHasNoLocation()
    {
        _homeConfig.Install(HomeAt(null, null));

        var coords = CreateSut().ResolveActiveCoordinates();

        coords.Should().BeNull();
    }

    [Fact]
    public void A_location_at_zero_latitude_and_longitude_is_a_location()
    {
        _homeConfig.Install(HomeAt(0, 0));

        var coords = CreateSut().ResolveActiveCoordinates();

        coords.Should().Be((0.0, 0.0));
    }

    [Fact]
    public void A_missing_location_is_logged_once_per_change_not_on_every_check()
    {
        var logger = Substitute.For<ILogger<SunTriggerPlugin>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var sut = CreateSut(logger);
        _homeConfig.Install(HomeAt(null, null));

        sut.ResolveActiveCoordinates();
        sut.ResolveActiveCoordinates();
        sut.ResolveActiveCoordinates();
        LogsAt(logger, LogLevel.Warning).Should().Be(1);

        _homeConfig.Install(HomeAt(52.2297, 21.0122));
        sut.ResolveActiveCoordinates();
        sut.ResolveActiveCoordinates();
        LogsAt(logger, LogLevel.Information).Should().Be(1);

        _homeConfig.Install(HomeAt(null, null));
        sut.ResolveActiveCoordinates();
        LogsAt(logger, LogLevel.Warning).Should().Be(2);
    }

    [Fact]
    public void ResolveActiveCoordinates_ReturnsNull_WhenNoHome()
    {
        var coords = CreateSut().ResolveActiveCoordinates();

        coords.Should().BeNull();
    }

    [Fact]
    public void CalculateNextFiring_UsesProvidedCoordinates()
    {
        var now = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);

        var warsawSunrise = SunTriggerPlugin.CalculateNextFiring(now, 52.2297, 21.0122, "Sunrise", 0);
        var nycSunrise = SunTriggerPlugin.CalculateNextFiring(now, 40.7128, -74.0060, "Sunrise", 0);

        warsawSunrise.Should().NotBe(DateTimeOffset.MaxValue);
        nycSunrise.Should().NotBe(DateTimeOffset.MaxValue);
        nycSunrise.Should().BeAfter(warsawSunrise);
    }

    public static TheoryData<string, double, double, string, int> Households() => new()
    {
        { "Tokyo", 35.6762, 139.6503, "Sunrise", 0 },
        { "Tokyo", 35.6762, 139.6503, "Sunrise", -30 },
        { "Tokyo", 35.6762, 139.6503, "Sunset", 0 },
        { "Sydney", -33.8688, 151.2093, "Sunrise", 0 },
        { "Auckland", -36.8485, 174.7633, "Sunset", 45 },
        { "Delhi", 28.6139, 77.2090, "Sunrise", 0 },
        { "Warsaw", 52.2297, 21.0122, "Sunrise", 0 },
        { "Warsaw", 52.2297, 21.0122, "Sunset", 0 },
        { "Los Angeles", 34.0522, -118.2437, "Sunset", 0 },
        { "Los Angeles", 34.0522, -118.2437, "Sunrise", 0 },
        { "New York", 40.7128, -74.0060, "Sunset", -20 },
        { "Honolulu", 21.3069, -157.8583, "Sunset", 0 },
        { "Warsaw", 52.2297, 21.0122, "Sunset", 600 },
        { "Sydney", -33.8688, 151.2093, "Sunset", -600 },
    };

    [Theory]
    [MemberData(nameof(Households))]
    public void A_sun_trigger_fires_once_a_day_wherever_the_home_is(
        string place, double latitude, double longitude, string sunEvent, int offsetMinutes)
    {
        foreach (var start in new[] { At("2026-11-19T03:00:00Z"), At("2026-06-20T15:30:00Z") })
        {
            var end = start.AddHours(48);
            var fires = new List<DateTimeOffset>();
            var now = start;
            while (true)
            {
                var next = SunTriggerPlugin.CalculateNextFiring(now, latitude, longitude, sunEvent, offsetMinutes);
                if (next >= end) break;
                next.Should().BeAfter(now, $"{place}: the next {sunEvent} is never one that has already passed");
                fires.Add(next);
                now = next.AddSeconds(60);
            }

            fires.Should().HaveCount(2, $"{place} sees one {sunEvent} a day, so 48 hours fire it twice");
            (fires[1] - fires[0]).Should().BeCloseTo(TimeSpan.FromDays(1), TimeSpan.FromMinutes(10));
        }
    }

    [Theory]
    [MemberData(nameof(Households))]
    public void A_sun_trigger_armed_at_any_moment_fires_at_the_next_event_within_a_day(
        string place, double latitude, double longitude, string sunEvent, int offsetMinutes)
    {
        var start = At("2026-11-19T00:00:00Z");
        for (var armedAt = start; armedAt < start.AddHours(48); armedAt = armedAt.AddMinutes(15))
        {
            var next = SunTriggerPlugin.CalculateNextFiring(armedAt, latitude, longitude, sunEvent, offsetMinutes);

            next.Should().BeAfter(armedAt, $"{place}: armed at {armedAt:O}");
            (next - armedAt).Should().BeLessThanOrEqualTo(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(10),
                $"{place}: armed at {armedAt:O}, the {sunEvent} of that evening or morning must not be skipped");
        }
    }

    [Theory]
    [InlineData("Warsaw", 52.2297, 21.0122, "Sunrise", "2026-02-15T18:07:00Z")]
    [InlineData("Warsaw", 52.2297, 21.0122, "Sunrise", "2026-03-19T20:30:00Z")]
    [InlineData("Oslo", 59.9139, 10.7522, "Sunrise", "2026-03-19T19:45:00Z")]
    [InlineData("Reykjavik", 64.1466, -21.9426, "Sunrise", "2026-09-21T21:10:00Z")]
    [InlineData("Los Angeles", 34.0522, -118.2437, "Sunset", "2026-03-19T09:00:00Z")]
    public void A_sun_trigger_armed_in_the_evening_does_not_fire_again_right_after_its_event(
        string place, double latitude, double longitude, string sunEvent, string armedAt)
    {
        var fired = SunTriggerPlugin.CalculateNextFiring(At(armedAt), latitude, longitude, sunEvent, 0);

        var next = SunTriggerPlugin.CalculateNextFiring(fired.AddSeconds(60), latitude, longitude, sunEvent, 0);

        (next - fired).Should().BeGreaterThan(TimeSpan.FromHours(12),
            $"{place}: the {sunEvent} that just fired is the same event, whatever hour it is computed at");
    }

    [Fact]
    public void A_los_angeles_sunset_trigger_re_armed_after_utc_midnight_fires_that_same_evening()
    {
        var reArmed = At("2026-11-20T00:15:00Z");

        var next = SunTriggerPlugin.CalculateNextFiring(reArmed, 34.0522, -118.2437, "Sunset", 0);

        (next - reArmed).Should().BeLessThan(TimeSpan.FromHours(1));
    }

    private static DateTimeOffset At(string instant) =>
        DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture);

    private static HomeConfig HomeAt(double? latitude, double? longitude) =>
        new("Home", latitude, longitude, 100, "Etc/UTC", null, null);

    private static int LogsAt(ILogger logger, LogLevel level) =>
        logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)call.GetArguments()[0]! == level);

    private SunTriggerPlugin CreateSut(ILogger<SunTriggerPlugin>? logger = null) => new(
        new Dictionary<string, string> { ["event"] = "Sunrise" },
        _homeConfig,
        logger ?? Substitute.For<ILogger<SunTriggerPlugin>>());
}
