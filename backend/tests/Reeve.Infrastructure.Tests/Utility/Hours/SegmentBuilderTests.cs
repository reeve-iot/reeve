using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class SegmentBuilderTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_held_power_value_counts_in_every_hour_it_lasts()
    {
        var hours = Fold(MeasurementKind.InstantaneousPower, "W", end: 4, heldUntil: 4, readings: [(0.5, 2000)]);

        Values(hours).Should().Equal((0, 1.0), (1, 2.0), (2, 2.0), (3, 2.0));
    }

    [Fact]
    public void A_run_of_a_few_minutes_counts_for_those_minutes_only()
    {
        var hours = Fold(MeasurementKind.InstantaneousPower, "W", end: 2, heldUntil: 2, readings: [(0.25, 1200), (0.30, 0)]);

        Values(hours).Should().Equal((0, 0.06), (1, 0.0));
    }

    [Fact]
    public void A_counter_counts_its_steps_and_a_reset_counts_the_new_reading_and_marks_the_hour()
    {
        var hours = Fold(MeasurementKind.CumulativeCounter, "kWh", end: 3, heldUntil: 3, readings: [(0.5, 100), (1.5, 103), (2.5, 1)]);

        Values(hours).Should().Equal((0, 0.0), (1, 3.0), (2, 1.0));
        hours.Select(hour => hour.Marks).Should().Equal(MeterHourMarks.None, MeterHourMarks.None, MeterHourMarks.CounterReset);
    }

    [Fact]
    public void A_counter_reading_exactly_on_the_hour_closes_the_hour_before_it()
    {
        var hours = Fold(MeasurementKind.CumulativeCounter, "Wh", end: 1, heldUntil: 5, readings: [(0.5, 1000), (1, 3000)]);

        Values(hours).Should().Equal((0, 2.0));
    }

    [Fact]
    public void A_delta_reading_exactly_on_the_hour_belongs_to_the_hour_that_starts_there()
    {
        var hours = Fold(MeasurementKind.DeltaUsage, "kWh", end: 2, heldUntil: 2, readings: [(0.5, 1), (1, 4)]);

        Values(hours).Should().Equal((0, 1.0), (1, 4.0));
    }

    [Fact]
    public void A_power_reading_exactly_on_the_hour_holds_from_that_hour_on()
    {
        var hours = Fold(MeasurementKind.InstantaneousPower, "W", end: 2, heldUntil: 2, readings: [(0, 1000), (1, 3000)]);

        Values(hours).Should().Equal((0, 1.0), (1, 3.0));
    }

    [Theory]
    [InlineData(MeasurementKind.CumulativeCounter, 15, 5.0)]
    [InlineData(MeasurementKind.DeltaUsage, 15, 15.0)]
    public void A_reading_that_arrives_after_its_hour_was_closed_counts_in_the_first_open_hour(
        MeasurementKind kind, double value, double expected)
    {
        var hours = Fold(kind, "kWh", start: 2, end: 3, heldUntil: 3, carried: (0.5, 10), readings: [(1.5, value)]);

        Values(hours).Should().Equal((2, expected));
    }

    [Fact]
    public void A_late_power_reading_holds_from_the_first_open_hour()
    {
        var hours = Fold(
            MeasurementKind.InstantaneousPower, "W", start: 2, end: 3, heldUntil: 3, carried: (0.5, 10), readings: [(1.5, 4000)]);

        Values(hours).Should().Equal((2, 4.0));
    }

    [Fact]
    public void A_reading_at_or_before_the_carried_one_is_ignored()
    {
        var hours = Fold(
            MeasurementKind.DeltaUsage, "kWh", start: 1, end: 2, heldUntil: 2, carried: (1, 7), readings: [(0.5, 100), (1, 7)]);

        Values(hours).Should().Equal((1, 0.0));
    }

    [Fact]
    public void Delta_readings_add_up_and_the_time_between_them_is_zero()
    {
        var hours = Fold(MeasurementKind.DeltaUsage, "Wh", end: 4, heldUntil: 4, readings: [(0.2, 500), (0.4, 500), (2.5, 2000)]);

        Values(hours).Should().Equal((0, 1.0), (1, 0.0), (2, 2.0), (3, 0.0));
    }

    [Fact]
    public void A_negative_counter_reading_is_skipped()
    {
        var hours = Fold(MeasurementKind.CumulativeCounter, "kWh", end: 1, heldUntil: 1, readings: [(0.1, 5), (0.2, -1), (0.3, 8)]);

        Values(hours).Should().Equal((0, 3.0));
    }

    [Theory]
    [InlineData(MeasurementKind.InstantaneousPower)]
    [InlineData(MeasurementKind.CumulativeCounter)]
    [InlineData(MeasurementKind.DeltaUsage)]
    public void The_hours_after_a_value_ended_are_not_written(MeasurementKind kind)
    {
        var hours = Fold(kind, kind == MeasurementKind.InstantaneousPower ? "W" : "kWh", end: 5, heldUntil: 1.5, readings: [(0.5, 1000)]);

        hours.Select(hour => (hour.HourUtc - Midnight).TotalHours).Should().Equal(0, 1);
    }

    [Fact]
    public void A_power_meter_in_a_unit_that_is_no_power_uses_nothing()
    {
        var hours = Fold(MeasurementKind.InstantaneousPower, "°C", end: 1, heldUntil: 1, readings: [(0, 21)]);

        Values(hours).Should().Equal((0, 0.0));
    }

    [Fact]
    public void A_counter_in_an_unknown_unit_counts_the_raw_values()
    {
        var hours = Fold(MeasurementKind.CumulativeCounter, "pulses", end: 1, heldUntil: 1, readings: [(0.1, 5), (0.3, 8)]);

        Values(hours).Should().Equal((0, 3.0));
    }

    [Fact]
    public void The_last_consumed_reading_is_remembered_and_one_after_the_end_is_not()
    {
        var segments = SegmentBuilder.For(
            MeasurementKind.InstantaneousPower, "W", new SegmentWindow(Midnight, At(1), MeterHourMarks.None, _ => { }), carried: null);

        segments.Add(new SourceReading(At(0.5), 10));
        segments.Add(new SourceReading(At(1), 20));

        segments.Last.Should().Be(new SourceReading(At(0.5), 10));
    }

    private static DateTimeOffset At(double hour) => Midnight.AddHours(hour);

    private static (int Hour, double Use)[] Values(IReadOnlyList<HourUse> hours) =>
        [.. hours.Select(hour => ((int)(hour.HourUtc - Midnight).TotalHours, Math.Round(hour.Use, 9)))];

    private static IReadOnlyList<HourUse> Fold(
        MeasurementKind kind,
        string unit,
        double end,
        double heldUntil,
        (double Hour, double Value)[] readings,
        double start = 0,
        (double Hour, double Value)? carried = null)
    {
        var folder = new HourFolder();
        var segments = SegmentBuilder.For(
            kind,
            unit,
            new SegmentWindow(At(start), At(end), MeterHourMarks.None, folder.Add),
            carried is { } before ? new SourceReading(At(before.Hour), before.Value) : null);
        foreach (var (hour, value) in readings) segments.Add(new SourceReading(At(hour), value));
        segments.Complete(At(heldUntil));
        return folder.ToHours();
    }
}
