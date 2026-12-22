using System.Globalization;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public class SunTriggerTests
{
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
    public void A_location_at_zero_latitude_and_longitude_is_a_location() =>
        NextFiring(new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero), 0, 0, "Sunrise", 0).Hour.Should().BeInRange(5, 6);

    [Fact]
    public void The_sun_rises_later_in_the_west()
    {
        var now = new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);

        NextFiring(now, 40.7128, -74.0060, "Sunrise", 0).Should().BeAfter(NextFiring(now, 52.2297, 21.0122, "Sunrise", 0));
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
                var next = NextFiring(now, latitude, longitude, sunEvent, offsetMinutes);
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
            var next = NextFiring(armedAt, latitude, longitude, sunEvent, offsetMinutes);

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
        var fired = NextFiring(At(armedAt), latitude, longitude, sunEvent, 0);

        var next = NextFiring(fired.AddSeconds(60), latitude, longitude, sunEvent, 0);

        (next - fired).Should().BeGreaterThan(TimeSpan.FromHours(12),
            $"{place}: the {sunEvent} that just fired is the same event, whatever hour it is computed at");
    }

    [Fact]
    public void A_los_angeles_sunset_trigger_re_armed_after_utc_midnight_fires_that_same_evening()
    {
        var reArmed = At("2026-11-20T00:15:00Z");

        var next = NextFiring(reArmed, 34.0522, -118.2437, "Sunset", 0);

        (next - reArmed).Should().BeLessThan(TimeSpan.FromHours(1));
    }

    private static DateTimeOffset At(string instant) =>
        DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture);

    private static DateTimeOffset NextFiring(
        DateTimeOffset after, double latitude, double longitude, string sunEvent, int offsetMinutes) =>
        ClockSchedule.Parse(BuiltInTriggerTypes.Sun, new Dictionary<string, string>
        {
            ["event"] = sunEvent,
            ["offsetMinutes"] = offsetMinutes.ToString(CultureInfo.InvariantCulture),
        }).NextAfter(after, new HomeClock(TimeZoneInfo.Utc, latitude, longitude))!.Value;
}
