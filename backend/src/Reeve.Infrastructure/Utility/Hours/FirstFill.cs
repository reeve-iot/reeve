using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed class FirstFill(ReeveDbContext db)
{
    private const int GapSample = 1000;

    private const int InsertBatch = 5000;

    private readonly DeviceTelemetryHourlyQueries hourlyQueries = new(db);

    private sealed record History(DateTimeOffset ClosedUntilUtc, SourceReading? Last, DateTimeOffset? FirstHourUtc, IReadOnlyList<HourUse> Hours);

    public async Task FillAsync(MeterSource meter, Held held, DateTimeOffset now, CancellationToken ct)
    {
        var history = await ReadHistoryAsync(meter, held, now, ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await ClaimAsync(meter, history, ct)) return;

        var replacedFrom = history.FirstHourUtc is { } first && first < history.ClosedUntilUtc ? first : history.ClosedUntilUtc;
        await db.MeterHours.Where(hour => hour.MeterId == meter.MeterId && hour.HourUtc >= replacedFrom).ExecuteDeleteAsync(ct);

        foreach (var batch in history.Hours.Chunk(InsertBatch))
        {
            await InsertAsync(meter.MeterId, batch, ct);
        }

        await transaction.CommitAsync(ct);
    }

    private IQueryable<TelemetrySample> SeriesOf(MeterSource meter) =>
        db.TelemetrySamples.AsNoTracking().Where(sample =>
            sample.LogicalDeviceId == meter.DeviceId && sample.MetricName == meter.Property && sample.NumericValue != null);

    private async Task<History> ReadHistoryAsync(MeterSource meter, Held held, DateTimeOffset now, CancellationToken ct)
    {
        var firstRaw = await SeriesOf(meter)
            .OrderBy(sample => sample.RecordedAtUtc).ThenBy(sample => sample.Id)
            .Select(sample => (DateTimeOffset?)sample.RecordedAtUtc)
            .FirstOrDefaultAsync(ct);
        var newest = await SeriesOf(meter)
            .OrderByDescending(sample => sample.RecordedAtUtc).ThenByDescending(sample => sample.Id)
            .Select(sample => sample.RecordedAtUtc)
            .Take(meter.Kind == MeasurementKind.InstantaneousPower ? GapSample : 1)
            .ToListAsync(ct);
        var firstRawHour = firstRaw is { } first ? UtcHour.StartOf(first) : (DateTimeOffset?)null;

        var aggregated = await hourlyQueries.GetHourlyAggregatesAsync(
            meter.DeviceId,
            meter.Property,
            DateTimeOffset.UnixEpoch,
            (firstRawHour ?? ClosingTime.CloseTo(now)) - UtcHour.Length,
            ct);

        var lastReadingAt = newest.Count > 0
            ? newest[0]
            : aggregated.Count > 0 ? aggregated[^1].Bucket + UtcHour.Length - TimeSpan.FromTicks(1) : (DateTimeOffset?)null;
        var heldUntilAt = held.Until(now, lastReadingAt);
        var end = lastReadingAt is null ? ClosingTime.CloseTo(now) : ClosingTime.EndFor(meter.Kind, now, heldUntilAt);
        var aggregateLimit = firstRawHour is { } raw && raw < end ? raw : end;
        var older = aggregated.Where(hour => hour.Bucket < aggregateLimit).ToList();

        var folder = new HourFolder();
        SourceReading? carried = null;
        var rawStart = firstRawHour;
        if (older.Count > 0)
        {
            if (meter.Kind == MeasurementKind.InstantaneousPower)
            {
                var until = firstRaw ?? heldUntilAt;
                carried = PowerHourEstimate.Fill(
                    older,
                    MeterScale.Of(meter.Kind, meter.Unit),
                    PowerHourEstimate.TypicalGap(newest),
                    until < end ? until : end,
                    folder.Add);
                rawStart = firstRaw;
            }
            else
            {
                carried = FillPoints(meter, older, aggregateLimit, heldUntilAt, folder);
            }
        }

        var last = carried;
        if (rawStart is { } start)
        {
            var segments = SegmentBuilder.For(
                meter.Kind, meter.Unit, new SegmentWindow(start, end, MeterHourMarks.None, folder.Add), carried);
            var readings = SeriesOf(meter)
                .OrderBy(sample => sample.RecordedAtUtc).ThenBy(sample => sample.Id)
                .Select(sample => new { sample.RecordedAtUtc, Value = sample.NumericValue!.Value });
            await foreach (var reading in readings.AsAsyncEnumerable().WithCancellation(ct))
            {
                segments.Add(new SourceReading(reading.RecordedAtUtc, reading.Value));
            }

            segments.Complete(heldUntilAt);
            last = segments.Last;
        }

        return new History(end, last, older.Count > 0 ? older[0].Bucket : firstRawHour, folder.Hours);
    }

    private static SourceReading? FillPoints(
        MeterSource meter,
        IReadOnlyList<DeviceTelemetryHourlyRow> hours,
        DateTimeOffset end,
        DateTimeOffset heldUntilAt,
        HourFolder folder)
    {
        var segments = SegmentBuilder.For(
            meter.Kind, meter.Unit, new SegmentWindow(hours[0].Bucket, end, MeterHourMarks.Estimated, folder.Add), carried: null);
        foreach (var hour in hours)
        {
            var value = meter.Kind == MeasurementKind.CumulativeCounter ? hour.Max : hour.Sum;
            if (value is { } read)
            {
                segments.Add(new SourceReading(hour.Bucket + UtcHour.Length - TimeSpan.FromTicks(1), read));
            }
        }

        segments.Complete(heldUntilAt);
        return segments.Last;
    }

    private async Task<bool> ClaimAsync(MeterSource meter, History history, CancellationToken ct) =>
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO utility.meter_ledgers AS ledger
                ("MeterId", "SourceDeviceId", "SourceProperty", "Unit", "MeasurementKind", "ClosedUntilUtc", "LastReadingAtUtc", "LastValue")
            SELECT meter."Id", @device, @property, @unit, @kind, @closed, @last_at, @last_value
            FROM utility.utility_meters AS meter
            WHERE meter."Id" = @id AND meter."SourceDeviceId" = @device AND meter."SourceProperty" = @property
                AND meter."Unit" = @unit AND meter."MeasurementKind" = @kind
            FOR SHARE
            ON CONFLICT ("MeterId") DO UPDATE SET
                "SourceDeviceId" = excluded."SourceDeviceId", "SourceProperty" = excluded."SourceProperty",
                "Unit" = excluded."Unit", "MeasurementKind" = excluded."MeasurementKind",
                "ClosedUntilUtc" = excluded."ClosedUntilUtc", "LastReadingAtUtc" = excluded."LastReadingAtUtc",
                "LastValue" = excluded."LastValue"
            WHERE (ledger."SourceDeviceId", ledger."SourceProperty", ledger."Unit", ledger."MeasurementKind")
                IS DISTINCT FROM
                (excluded."SourceDeviceId", excluded."SourceProperty", excluded."Unit", excluded."MeasurementKind")
            """,
            [
                Value("id", NpgsqlDbType.Uuid, meter.MeterId),
                Value("device", NpgsqlDbType.Uuid, meter.DeviceId),
                Value("property", NpgsqlDbType.Text, meter.Property),
                Value("unit", NpgsqlDbType.Text, meter.Unit),
                Value("kind", NpgsqlDbType.Integer, (int)meter.Kind),
                Value("closed", NpgsqlDbType.TimestampTz, history.ClosedUntilUtc),
                Value("last_at", NpgsqlDbType.TimestampTz, history.Last?.AtUtc),
                Value("last_value", NpgsqlDbType.Double, history.Last?.Value),
            ],
            ct) > 0;

    private Task InsertAsync(Guid meterId, HourUse[] hours, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO utility.meter_hours ("MeterId", "HourUtc", "Use", "Marks")
            SELECT @id, hours.hour, hours.use, hours.marks
            FROM unnest(@hour, @use, @marks) AS hours(hour, use, marks)
            """,
            [
                Value("id", NpgsqlDbType.Uuid, meterId),
                Value("hour", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, hours.Select(hour => hour.HourUtc).ToArray()),
                Value("use", NpgsqlDbType.Array | NpgsqlDbType.Double, hours.Select(hour => hour.Use).ToArray()),
                Value("marks", NpgsqlDbType.Array | NpgsqlDbType.Smallint, hours.Select(hour => (short)hour.Marks).ToArray()),
            ],
            ct);

    private static NpgsqlParameter Value(string name, NpgsqlDbType type, object? value) =>
        new(name, type) { Value = value ?? DBNull.Value };
}
