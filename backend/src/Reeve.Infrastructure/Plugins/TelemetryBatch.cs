using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class TelemetryBatch
{
    private readonly List<TelemetrySample> rows = [];

    public void Add(TelemetrySample sample) => rows.Add(sample);

    public bool IsEmpty => rows.Count == 0;

    public async Task WriteAsync(ReeveDbContext dbContext, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var ordered = rows.OrderBy(r => r.RecordedAtUtc).ThenBy(r => r.Id).ToArray();

        var ids = new Guid[ordered.Length];
        var devices = new Guid[ordered.Length];
        var recorded = new DateTimeOffset[ordered.Length];
        var metrics = new string[ordered.Length];
        var numbers = new double?[ordered.Length];
        var texts = new string?[ordered.Length];
        var flags = new bool?[ordered.Length];
        var units = new string?[ordered.Length];
        var qualities = new string?[ordered.Length];
        for (var i = 0; i < ordered.Length; i++)
        {
            var row = ordered[i];
            ids[i] = row.Id;
            devices[i] = row.LogicalDeviceId;
            recorded[i] = row.RecordedAtUtc;
            metrics[i] = row.MetricName;
            numbers[i] = row.NumericValue;
            texts[i] = row.TextValue;
            flags[i] = row.BoolValue;
            units[i] = row.Unit;
            qualities[i] = row.Quality;
        }

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO telemetry.device_telemetry
                ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "TextValue", "BoolValue", "Unit", "Quality")
            SELECT * FROM unnest(@id, @device, @recorded, @metric, @number, @text, @flag, @unit, @quality)
            ON CONFLICT ("RecordedAtUtc", "Id") DO NOTHING
            """,
            [
                Column("id", NpgsqlDbType.Uuid, ids),
                Column("device", NpgsqlDbType.Uuid, devices),
                Column("recorded", NpgsqlDbType.TimestampTz, recorded),
                Column("metric", NpgsqlDbType.Text, metrics),
                Column("number", NpgsqlDbType.Double, numbers),
                Column("text", NpgsqlDbType.Text, texts),
                Column("flag", NpgsqlDbType.Boolean, flags),
                Column("unit", NpgsqlDbType.Text, units),
                Column("quality", NpgsqlDbType.Text, qualities),
            ],
            cancellationToken);
    }

    private static NpgsqlParameter Column(string name, NpgsqlDbType elementType, object values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values };
}
