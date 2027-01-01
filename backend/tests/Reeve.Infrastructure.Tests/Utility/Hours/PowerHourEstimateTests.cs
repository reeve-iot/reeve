using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class PowerHourEstimateTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_typical_gap_is_the_median_distance_between_readings() =>
        PowerHourEstimate.TypicalGap([At(0), At(0.1), At(0.2), At(5)]).Should().Be(TimeSpan.FromMinutes(6));

    [Fact]
    public void One_reading_has_no_typical_gap() => PowerHourEstimate.TypicalGap([At(0)]).Should().BeNull();

    [Fact]
    public void An_hour_is_its_average_for_the_share_the_readings_cover_and_its_minimum_for_the_rest()
    {
        var folder = new HourFolder();

        var carried = PowerHourEstimate.Fill(
            [Row(0, count: 3, minimum: 100, average: 1100), Row(2, count: 60, minimum: 200, average: 500)],
            MeterScale.Of(MeasurementKind.InstantaneousPower, "W"),
            TimeSpan.FromMinutes(5),
            At(3.5),
            folder.Add);

        folder.ToHours().Select(hour => Math.Round(hour.Use, 9)).Should().Equal(0.35, 0.1, 0.5, 0.1);
        folder.ToHours().Should().OnlyContain(hour => hour.Marks == MeterHourMarks.Estimated);
        carried!.Value.Value.Should().Be(200);
    }

    private static DateTimeOffset At(double hour) => Midnight.AddHours(hour);

    private static DeviceTelemetryHourlyRow Row(int hour, long count, double minimum, double average) =>
        new() { Bucket = At(hour), Count = count, Min = minimum, Avg = average };
}
