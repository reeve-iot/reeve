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
        var raw = await ReadExtentAsync(meter, ct);
        var aggregated = await hourlyQueries.GetHourlyAggregatesAsync(
            meter.DeviceId, meter.Property, DateTimeOffset.UnixEpoch, raw.LastAggregateBucket(now), ct);

        var history = new HistoryBuilder(meter, held, now, raw, aggregated);
        if (history.RawFromUtc is not null) await StreamRawAsync(meter, history, ct);

        return history.Complete();
    }

    private async Task<RawExtent> ReadExtentAsync(MeterSource meter, CancellationToken ct)
    {
        var first = await SeriesOf(meter)
            .OrderBy(sample => sample.RecordedAtUtc).ThenBy(sample => sample.Id)
            .Select(sample => (DateTimeOffset?)sample.RecordedAtUtc)
            .FirstOrDefaultAsync(ct);
        var newest = await SeriesOf(meter)
            .OrderByDescending(sample => sample.RecordedAtUtc).ThenByDescending(sample => sample.Id)
            .Select(sample => sample.RecordedAtUtc)
            .Take(meter.Kind == MeasurementKind.InstantaneousPower ? GapSample : 1)
            .ToListAsync(ct);
        return new RawExtent(first, newest);
    }

    private async Task StreamRawAsync(MeterSource meter, HistoryBuilder history, CancellationToken ct)
    {
        var readings = SeriesOf(meter)
            .OrderBy(sample => sample.RecordedAtUtc).ThenBy(sample => sample.Id)
            .Select(sample => new { sample.RecordedAtUtc, Value = sample.NumericValue!.Value });
        await foreach (var reading in readings.AsAsyncEnumerable().WithCancellation(ct))
        {
            history.Add(new SourceReading(reading.RecordedAtUtc, reading.Value));
        }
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
