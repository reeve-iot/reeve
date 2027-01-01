using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class ClosingTimeTests
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(9, 59, 11)]
    [InlineData(10, 0, 12)]
    public void An_hour_closes_ten_minutes_after_it_ends(int minutes, int seconds, int closedTo) =>
        ClosingTime.CloseTo(Noon.AddMinutes(minutes).AddSeconds(seconds)).Should().Be(new DateTimeOffset(2026, 3, 10, closedTo, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 60)]
    [InlineData(59, 11)]
    public void The_next_run_is_ten_minutes_past_the_next_hour(int minute, int minutesLeft) =>
        ClosingTime.UntilNextRun(Noon.AddMinutes(minute)).Should().Be(TimeSpan.FromMinutes(minutesLeft));

    [Theory]
    [InlineData(MeasurementKind.InstantaneousPower, -5, -5)]
    [InlineData(MeasurementKind.InstantaneousPower, -49, 0)]
    [InlineData(MeasurementKind.CumulativeCounter, -5, 0)]
    [InlineData(MeasurementKind.DeltaUsage, -5, 0)]
    public void Only_a_power_meter_waits_for_a_value_that_ended_and_for_two_days_at_most(
        MeasurementKind kind, int heldHoursAgo, int endHoursAgo)
    {
        var now = Noon.AddMinutes(30);

        ClosingTime.EndFor(kind, now, Noon.AddHours(heldHoursAgo).AddMinutes(30)).Should().Be(Noon.AddHours(endHoursAgo));
    }
}
