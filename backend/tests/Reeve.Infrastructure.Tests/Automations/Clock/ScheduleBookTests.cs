using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Clock;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Clock;

public sealed class ScheduleBookTests
{
    private static readonly HomeClock Utc = new(TimeZoneInfo.Utc, null, null);
    private static readonly HomeClock Warsaw = new(TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw"), 52.23, 21.01);

    [Fact]
    public void An_occurrence_that_is_due_now_runs()
    {
        var page = Open("0 7 * * *", start: At("2026-05-04T06:00:00Z"), now: At("2026-05-04T07:00:00Z"));

        page.Should().Be(new SchedulePage(At("2026-05-04T07:00:00Z"), null, At("2026-05-05T07:00:00Z")));
    }

    [Theory]
    [InlineData("2026-05-04T07:09:00Z")]
    [InlineData("2026-05-04T07:10:00Z")]
    public void An_occurrence_of_at_most_ten_minutes_ago_still_runs(string now)
    {
        var page = Open("0 7 * * *", start: At("2026-05-03T07:00:00Z"), now: At(now));

        page.Due.Should().Be(At("2026-05-04T07:00:00Z"));
        page.Missed.Should().BeNull();
    }

    [Fact]
    public void An_occurrence_of_more_than_ten_minutes_ago_is_missed()
    {
        var page = Open("0 7 * * *", start: At("2026-05-03T07:00:00Z"), now: At("2026-05-04T07:11:00Z"));

        page.Should().Be(new SchedulePage(null, At("2026-05-04T07:00:00Z"), At("2026-05-05T07:00:00Z")));
    }

    [Fact]
    public void Of_several_missed_occurrences_the_first_is_named()
    {
        var page = Open("0 * * * *", start: At("2026-05-03T07:00:00Z"), now: At("2026-05-04T07:30:00Z"));

        page.Missed.Should().Be(At("2026-05-03T08:00:00Z"));
    }

    [Fact]
    public void A_schedule_of_every_minute_runs_once_after_a_long_pause_and_misses_nothing()
    {
        var page = Open("* * * * *", start: At("2026-05-03T07:00:00Z"), now: At("2026-05-04T07:30:20Z"));

        page.Should().Be(new SchedulePage(At("2026-05-04T07:30:00Z"), null, At("2026-05-04T07:31:00Z")));
    }

    [Fact]
    public void A_handled_occurrence_does_not_run_again()
    {
        var page = Open("0 7 * * *", start: At("2026-05-04T07:00:00Z"), now: At("2026-05-04T07:00:30Z"));

        page.Should().Be(new SchedulePage(null, null, At("2026-05-05T07:00:00Z")));
    }

    [Fact]
    public void A_start_point_ahead_of_the_clock_runs_nothing()
    {
        var page = Open("* * * * *", start: At("2026-05-04T07:05:00Z"), now: At("2026-05-04T07:00:00Z"));

        page.Should().Be(new SchedulePage(null, null, At("2026-05-04T07:01:00Z")));
    }

    [Fact]
    public void The_start_point_is_the_later_of_the_mark_and_the_last_edit()
    {
        var created = At("2026-01-01T00:00:00Z");
        var edited = At("2026-05-04T07:05:00Z");

        ScheduleBook.StartPoint(null, created, created).Should().Be(created);
        ScheduleBook.StartPoint(At("2026-05-04T07:00:00Z"), created, edited).Should().Be(edited);
        ScheduleBook.StartPoint(At("2026-05-04T08:00:00Z"), created, edited).Should().Be(At("2026-05-04T08:00:00Z"));
    }

    [Fact]
    public void An_occurrence_in_the_hour_that_the_clocks_skip_runs_once_when_they_have_moved()
    {
        var start = At("2026-03-28T12:00:00Z");

        var page = Open("30 2 * * *", start, now: At("2026-03-29T01:00:00Z"), Warsaw);

        page.Due.Should().Be(At("2026-03-29T01:00:00Z"));
        page.Next.Should().Be(At("2026-03-30T00:30:00Z"));
    }

    [Fact]
    public void An_occurrence_in_the_hour_that_the_clocks_repeat_runs_once()
    {
        var first = Open("30 2 * * *", start: At("2026-10-24T12:00:00Z"), now: At("2026-10-25T00:30:00Z"), Warsaw);
        var second = Open("30 2 * * *", start: At("2026-10-25T00:30:00Z"), now: At("2026-10-25T01:30:00Z"), Warsaw);

        first.Due.Should().Be(At("2026-10-25T00:30:00Z"));
        second.Should().Be(new SchedulePage(null, null, At("2026-10-26T01:30:00Z")));
    }

    [Fact]
    public void A_changed_time_zone_moves_the_next_occurrence()
    {
        var now = At("2026-05-04T03:00:00Z");

        Open("0 7 * * *", now, now, Utc).Next.Should().Be(At("2026-05-04T07:00:00Z"));
        Open("0 7 * * *", now, now, Warsaw).Next.Should().Be(At("2026-05-04T05:00:00Z"));
    }

    [Theory]
    [InlineData("Sunrise", 0, 3, 5)]
    [InlineData("Sunrise", -60, 2, 4)]
    [InlineData("Sunset", 0, 18, 20)]
    [InlineData("Sunset", 30, 18, 20)]
    public void A_sun_schedule_follows_the_sun_at_the_home(string sunEvent, int offsetMinutes, int fromHourUtc, int untilHourUtc)
    {
        var midnight = At("2026-05-04T00:00:00Z");

        var next = ScheduleBook.Open(Sun(sunEvent, offsetMinutes), midnight, midnight, Warsaw).Next;

        next.Should().BeOnOrAfter(midnight.AddHours(fromHourUtc)).And.BeBefore(midnight.AddHours(untilHourUtc));
    }

    [Fact]
    public void A_sun_occurrence_that_was_handled_does_not_run_again_and_the_next_one_is_a_day_later()
    {
        var midnight = At("2026-05-04T00:00:00Z");
        var schedule = Sun("Sunrise", 0);
        var sunrise = ScheduleBook.Open(schedule, midnight, midnight, Warsaw).Next!.Value;

        ScheduleBook.Open(schedule, midnight, sunrise, Warsaw).Due.Should().Be(sunrise);
        var after = ScheduleBook.Open(schedule, sunrise, sunrise.AddMinutes(20), Warsaw);

        after.Due.Should().BeNull();
        after.Missed.Should().BeNull();
        after.Next.Should().BeCloseTo(sunrise.AddDays(1), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void A_sun_time_holds_no_fraction_that_a_stored_mark_would_lose()
    {
        var midnight = At("2026-05-04T00:00:00Z");

        var next = ScheduleBook.Open(Sun("Sunset", 0), midnight, midnight, Warsaw).Next!.Value;

        (next.Ticks % TimeSpan.TicksPerSecond).Should().Be(0);
    }

    [Fact]
    public void A_sun_schedule_has_no_occurrence_without_coordinates()
    {
        var page = ScheduleBook.Open(Sun("Sunrise", 0), At("2026-05-01T00:00:00Z"), At("2026-05-04T00:00:00Z"), Utc);

        page.Should().Be(new SchedulePage(null, null, null));
    }

    [Fact]
    public void A_sun_schedule_has_no_occurrence_while_the_sun_does_not_set()
    {
        var north = new HomeClock(TimeZoneInfo.Utc, 78.2, 15.6);

        var page = ScheduleBook.Open(Sun("Sunset", 0), At("2026-06-20T00:00:00Z"), At("2026-06-21T00:00:00Z"), north);

        page.Should().Be(new SchedulePage(null, null, null));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"cronExpression":"every morning"}""")]
    public void A_schedule_that_cannot_be_read_is_refused(string configurationJson)
    {
        var parse = () => ClockSchedule.Parse("Cron", Reeve.Infrastructure.Automations.TriggerConfiguration.Parse(configurationJson));

        parse.Should().Throw<FormatException>();
    }

    private static SchedulePage Open(string cron, DateTimeOffset start, DateTimeOffset now, HomeClock? home = null) =>
        ScheduleBook.Open(
            ClockSchedule.Parse("cron", new Dictionary<string, string> { ["cronExpression"] = cron }), start, now, home ?? Utc);

    private static ClockSchedule Sun(string sunEvent, int offsetMinutes) =>
        ClockSchedule.Parse("Sun", new Dictionary<string, string>
        {
            ["event"] = sunEvent,
            ["offsetMinutes"] = offsetMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);
}
