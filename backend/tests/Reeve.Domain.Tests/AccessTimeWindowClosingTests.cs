using AwesomeAssertions;
using Reeve.Domain.Authorization;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class AccessTimeWindowClosingTests
{
    private const string Warsaw = "Europe/Warsaw";

    private static readonly DateTimeOffset WednesdayAt1959Warsaw = new(2026, 11, 18, 19, 59, 0, TimeSpan.FromHours(1));

    public static TheoryData<string, (DayOfWeek, TimeOnly, TimeOnly)[], DateTimeOffset, DateTimeOffset?> Cases => new()
    {
        { "an evening window closes at its end", [W(DayOfWeek.Wednesday, "16:00", "20:00")], WednesdayAt1959Warsaw, At(18, "20:00") },
        { "a window across midnight closes the next morning", [W(DayOfWeek.Wednesday, "22:00", "06:00")], At(18, "23:00"), At(19, "06:00") },
        { "the morning part of yesterday's window closes today", [W(DayOfWeek.Tuesday, "22:00", "06:00")], At(18, "05:00"), At(18, "06:00") },
        { "an adjacent window carries the view on", [W(DayOfWeek.Wednesday, "16:00", "20:00"), W(DayOfWeek.Wednesday, "20:00", "22:00")], WednesdayAt1959Warsaw, At(18, "22:00") },
        { "the later of two overlapping windows wins", [W(DayOfWeek.Wednesday, "16:00", "20:00"), W(DayOfWeek.Wednesday, "19:00", "21:00")], WednesdayAt1959Warsaw, At(18, "21:00") },
        { "outside every window there is nothing to close", [W(DayOfWeek.Thursday, "16:00", "20:00")], WednesdayAt1959Warsaw, null },
        { "no windows means no restriction", [], WednesdayAt1959Warsaw, null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_view_closes_when_the_open_window_ends(
        string because, (DayOfWeek, TimeOnly, TimeOnly)[] windows, DateTimeOffset now, DateTimeOffset? expected)
    {
        AccessTimeWindows.ClosesAt(windows, now, Warsaw).Should().Be(expected, because);
    }

    [Fact]
    public void An_unknown_home_time_zone_closes_nothing()
    {
        AccessTimeWindows.ClosesAt([W(DayOfWeek.Wednesday, "16:00", "20:00")], WednesdayAt1959Warsaw, "Not/AZone").Should().BeNull();
    }

    private static (DayOfWeek, TimeOnly, TimeOnly) W(DayOfWeek day, string start, string end) =>
        (day, TimeOnly.Parse(start), TimeOnly.Parse(end));

    private static DateTimeOffset At(int novemberDay, string time) =>
        new DateTimeOffset(2026, 11, novemberDay, 0, 0, 0, TimeSpan.FromHours(1)).Add(TimeOnly.Parse(time).ToTimeSpan());
}
