using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class HistoryBuilderTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Now = Midnight.AddHours(5.5);

    [Fact]
    public void A_meter_without_any_reading_is_closed_up_to_the_last_full_hour_and_has_no_hours()
    {
        var builder = Builder(MeasurementKind.CumulativeCounter, new Held.Now(), Raw(), []);

        var history = builder.Complete();

        builder.RawFromUtc.Should().BeNull();
        history.ClosedUntilUtc.Should().Be(At(5));
        history.FirstHourUtc.Should().BeNull();
        history.Last.Should().BeNull();
        history.Hours.Should().BeEmpty();
    }

    [Fact]
    public void Readings_without_aggregates_are_counted_from_the_hour_of_the_first_one()
    {
        var builder = Builder(MeasurementKind.CumulativeCounter, new Held.Now(), Raw(1.5, 2.5), []);
        builder.Add(new SourceReading(At(1.5), 10));
        builder.Add(new SourceReading(At(2.5), 14));

        var history = builder.Complete();

        builder.RawFromUtc.Should().Be(At(1));
        history.FirstHourUtc.Should().Be(At(1));
        history.Hours.Select(hour => (hour.HourUtc, hour.Use, hour.Marks)).Should().Equal(
            (At(1), 0, MeterHourMarks.None),
            (At(2), 4, MeterHourMarks.None),
            (At(3), 0, MeterHourMarks.None),
            (At(4), 0, MeterHourMarks.None));
        history.Last.Should().Be(new SourceReading(At(2.5), 14));
    }

    [Fact]
    public void Aggregates_without_readings_are_estimates_and_the_last_one_is_carried_on()
    {
        var builder = Builder(
            MeasurementKind.CumulativeCounter, new Held.Now(), Raw(), [Counter(1, 100), Counter(2, 103)]);

        var history = builder.Complete();

        builder.RawFromUtc.Should().BeNull();
        history.FirstHourUtc.Should().Be(At(1));
        history.Hours.Where(hour => hour.Use > 0).Select(hour => (hour.HourUtc, hour.Use)).Should().Equal((At(2), 3));
        history.Hours.Should().OnlyContain(hour => hour.Marks == MeterHourMarks.Estimated);
        history.Last!.Value.Value.Should().Be(103);
    }

    [Fact]
    public void The_readings_take_over_from_the_aggregates_at_the_hour_of_the_first_one()
    {
        var builder = Builder(
            MeasurementKind.CumulativeCounter,
            new Held.Now(),
            Raw(3.5),
            [Counter(1, 100), Counter(2, 103), Counter(3, 500)]);
        builder.Add(new SourceReading(At(3.5), 108));

        var history = builder.Complete();

        builder.RawFromUtc.Should().Be(At(3));
        history.Hours.Where(hour => hour.Use > 0).Select(hour => (hour.HourUtc, hour.Use, hour.Marks)).Should().Equal(
            (At(2), 3, MeterHourMarks.Estimated),
            (At(3), 5, MeterHourMarks.None));
    }

    [Fact]
    public void A_power_meter_holds_its_aggregated_minimum_up_to_the_first_reading_itself()
    {
        var builder = Builder(
            MeasurementKind.InstantaneousPower, new Held.Now(), Raw(3.5), [Power(1, minimum: 1000, average: 1000)]);
        builder.Add(new SourceReading(At(3.5), 2000));

        var history = builder.Complete();

        builder.RawFromUtc.Should().Be(At(3.5));
        history.Hours.Select(hour => (hour.HourUtc, Math.Round(hour.Use, 9))).Should().Equal(
            (At(1), 1), (At(2), 1), (At(3), 1.5), (At(4), 2));
    }

    [Theory]
    [InlineData(MeasurementKind.InstantaneousPower, 2, 1)]
    [InlineData(MeasurementKind.CumulativeCounter, 5, 2)]
    public void A_silent_power_meter_stays_open_from_the_hour_it_fell_silent_and_a_counter_does_not(
        MeasurementKind kind, int closedUntil, int lastHour)
    {
        var builder = Builder(kind, new Held.LastHeard(At(2.25)), Raw(1.5), []);
        builder.Add(new SourceReading(At(1.5), 1000));

        var history = builder.Complete();

        history.ClosedUntilUtc.Should().Be(At(closedUntil));
        history.Hours[^1].HourUtc.Should().Be(At(lastHour));
    }

    [Fact]
    public void Aggregates_are_read_only_for_hours_before_the_first_reading_or_before_the_last_closed_hour()
    {
        Raw(3.5).LastAggregateBucket(Now).Should().Be(At(2));
        Raw().LastAggregateBucket(Now).Should().Be(At(4));
    }

    private static HistoryBuilder Builder(
        MeasurementKind kind, Held held, RawExtent raw, IReadOnlyList<DeviceTelemetryHourlyRow> aggregated) =>
        new(
            new MeterSource(Guid.NewGuid(), Guid.NewGuid(), "value", kind == MeasurementKind.InstantaneousPower ? "W" : "kWh", kind),
            held,
            Now,
            raw,
            aggregated);

    private static RawExtent Raw(params double[] hours) =>
        new(hours.Length > 0 ? At(hours[0]) : null, [.. hours.Reverse().Select(At)]);

    private static DeviceTelemetryHourlyRow Counter(int hour, double maximum) =>
        new() { Bucket = At(hour), Count = 1, Max = maximum };

    private static DeviceTelemetryHourlyRow Power(int hour, double minimum, double average) =>
        new() { Bucket = At(hour), Count = 60, Min = minimum, Avg = average };

    private static DateTimeOffset At(double hour) => Midnight.AddHours(hour);
}
