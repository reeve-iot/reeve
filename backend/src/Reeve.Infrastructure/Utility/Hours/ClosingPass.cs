using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed record LedgerMove(
    MeterSource Meter,
    DateTimeOffset WasClosedUntilUtc,
    DateTimeOffset ClosedUntilUtc,
    SourceReading? Last,
    IReadOnlyList<HourUse> Hours)
{
    public static LedgerMove? For(MeterBook.Current book, IReadOnlyList<SourceReading> readings, Held held, DateTimeOffset now)
    {
        var lastReadingAt = readings.Count > 0 ? readings[^1].AtUtc : book.Last?.AtUtc;
        var heldUntilAt = held.Until(now, lastReadingAt);
        var end = ClosingTime.EndFor(book.Source.Kind, now, heldUntilAt);
        if (end <= book.ClosedUntilUtc) return null;

        var folder = new HourFolder();
        var segments = SegmentBuilder.For(
            book.Source.Kind, book.Source.Unit, new SegmentWindow(book.ClosedUntilUtc, end, MeterHourMarks.None, folder.Add), book.Last);
        segments.Replay(readings, heldUntilAt);

        return new LedgerMove(book.Source, book.ClosedUntilUtc, end, segments.Last, folder.ToHours());
    }
}

internal sealed record ClosingPlan(
    IReadOnlyList<LedgerMove> Moves,
    IReadOnlyList<MeterSource> Pending,
    IReadOnlyList<MeterBook.Current> Ahead,
    IReadOnlyDictionary<Guid, Held> Held);

internal sealed class ClosingPass(ReeveDbContext db, HeldUntilReader heldUntil)
{
    public async Task<ClosingPlan> PlanAsync(DateTimeOffset now, CancellationToken ct)
    {
        var books = await MeterBook.LoadAsync(db, ct);
        var held = await heldUntil.ReadAsync([.. books.Select(book => book.Source)], now, ct);
        var closeTo = ClosingTime.CloseTo(now);
        var due = books.OfType<MeterBook.Current>()
            .Where(book => book.ClosedUntilUtc < closeTo)
            .ToList();
        var moves = new List<LedgerMove>();
        await OpenReadings.ForEachAsync(
            db,
            due,
            (book, readings) =>
            {
                if (LedgerMove.For(book, readings, held[book.Source.MeterId], now) is { } move) moves.Add(move);
            },
            ct);

        return new ClosingPlan(
            moves,
            [.. books.OfType<MeterBook.Pending>().Select(book => book.Source)],
            [.. books.OfType<MeterBook.Current>().Where(book => book.ClosedUntilUtc > now + UtcHour.Length)],
            held);
    }

    public async Task WriteAsync(IReadOnlyList<LedgerMove> moves, CancellationToken ct)
    {
        if (moves.Count == 0) return;

        var hours = moves.SelectMany(move => move.Hours.Select(hour => (move.Meter.MeterId, Hour: hour))).ToList();
        await db.Database.ExecuteSqlRawAsync(
            """
            WITH pass AS (
                SELECT * FROM unnest(@id, @was_closed, @device, @property, @unit, @kind, @closed, @last_at, @last_value)
                    AS read_as(id, was_closed, device, property, unit, kind, closed, last_at, last_value)
            ), moved AS (
                UPDATE utility.meter_ledgers AS ledger
                SET "ClosedUntilUtc" = pass.closed, "LastReadingAtUtc" = pass.last_at, "LastValue" = pass.last_value
                FROM pass
                WHERE ledger."MeterId" = pass.id AND ledger."ClosedUntilUtc" = pass.was_closed
                    AND ledger."SourceDeviceId" = pass.device AND ledger."SourceProperty" = pass.property
                    AND ledger."Unit" = pass.unit AND ledger."MeasurementKind" = pass.kind
                RETURNING ledger."MeterId" AS id
            )
            INSERT INTO utility.meter_hours ("MeterId", "HourUtc", "Use", "Marks")
            SELECT hours.id, hours.hour, hours.use, hours.marks
            FROM unnest(@hour_id, @hour, @use, @marks) AS hours(id, hour, use, marks)
            JOIN moved ON moved.id = hours.id
            """,
            [
                Column("id", NpgsqlDbType.Uuid, moves.Select(move => move.Meter.MeterId).ToArray()),
                Column("was_closed", NpgsqlDbType.TimestampTz, moves.Select(move => move.WasClosedUntilUtc).ToArray()),
                Column("device", NpgsqlDbType.Uuid, moves.Select(move => move.Meter.DeviceId).ToArray()),
                Column("property", NpgsqlDbType.Text, moves.Select(move => move.Meter.Property).ToArray()),
                Column("unit", NpgsqlDbType.Text, moves.Select(move => move.Meter.Unit).ToArray()),
                Column("kind", NpgsqlDbType.Integer, moves.Select(move => (int)move.Meter.Kind).ToArray()),
                Column("closed", NpgsqlDbType.TimestampTz, moves.Select(move => move.ClosedUntilUtc).ToArray()),
                Column("last_at", NpgsqlDbType.TimestampTz, moves.Select(move => move.Last?.AtUtc).ToArray()),
                Column("last_value", NpgsqlDbType.Double, moves.Select(move => move.Last?.Value).ToArray()),
                Column("hour_id", NpgsqlDbType.Uuid, hours.Select(hour => hour.MeterId).ToArray()),
                Column("hour", NpgsqlDbType.TimestampTz, hours.Select(hour => hour.Hour.HourUtc).ToArray()),
                Column("use", NpgsqlDbType.Double, hours.Select(hour => hour.Hour.Use).ToArray()),
                Column("marks", NpgsqlDbType.Smallint, hours.Select(hour => (short)hour.Hour.Marks).ToArray()),
            ],
            ct);
    }

    private static NpgsqlParameter Column(string name, NpgsqlDbType elementType, object values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values };
}
