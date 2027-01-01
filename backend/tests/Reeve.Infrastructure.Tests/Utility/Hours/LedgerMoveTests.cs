using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class LedgerMoveTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_meter_already_closed_up_to_the_last_full_hour_does_not_move() =>
        LedgerMove.For(Book(MeasurementKind.CumulativeCounter, closedUntil: 5), [], new Held.Now(), At(5.5))
            .Should().BeNull();

    [Fact]
    public void The_carried_reading_is_the_baseline_of_the_next_one()
    {
        var book = Book(MeasurementKind.CumulativeCounter, closedUntil: 3, last: new SourceReading(At(2.5), 100));

        var move = LedgerMove.For(book, [new SourceReading(At(3.5), 107)], new Held.Now(), At(5.5))!;

        move.WasClosedUntilUtc.Should().Be(At(3));
        move.ClosedUntilUtc.Should().Be(At(5));
        move.Hours.Select(hour => (hour.HourUtc, hour.Use)).Should().Equal((At(3), 7), (At(4), 0));
        move.Last.Should().Be(new SourceReading(At(3.5), 107));
    }

    [Fact]
    public void A_silent_power_meter_waits_at_the_hour_it_fell_silent_for_two_days()
    {
        var book = Book(MeasurementKind.InstantaneousPower, closedUntil: 1, last: new SourceReading(At(0.5), 1000));

        var move = LedgerMove.For(book, [], new Held.LastHeard(At(3.5)), At(3.5).AddDays(2))!;

        move.ClosedUntilUtc.Should().Be(At(3));
        move.Hours.Select(hour => (hour.HourUtc, hour.Use)).Should().Equal((At(1), 1), (At(2), 1));
        LedgerMove.For(book with { ClosedUntilUtc = At(3) }, [], new Held.LastHeard(At(3.5)), At(3.5).AddDays(2))
            .Should().BeNull();
    }

    [Fact]
    public void After_two_days_of_silence_everything_closes_and_the_silent_hours_get_no_row()
    {
        var book = Book(MeasurementKind.InstantaneousPower, closedUntil: 3, last: new SourceReading(At(0.5), 1000));

        var move = LedgerMove.For(book, [], new Held.LastHeard(At(3.5)), At(52.5))!;

        move.ClosedUntilUtc.Should().Be(At(52));
        move.Hours.Select(hour => (hour.HourUtc, hour.Use)).Should().Equal((At(3), 0.5));
    }

    private static MeterBook.Current Book(MeasurementKind kind, int closedUntil, SourceReading? last = null) =>
        new(
            new MeterSource(Guid.NewGuid(), Guid.NewGuid(), "value", kind == MeasurementKind.InstantaneousPower ? "W" : "kWh", kind),
            At(closedUntil),
            last);

    private static DateTimeOffset At(double hour) => Midnight.AddHours(hour);
}
