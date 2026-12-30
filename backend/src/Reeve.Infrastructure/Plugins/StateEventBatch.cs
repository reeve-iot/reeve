using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class StateEventBatch
{
    private readonly List<DeviceStateEvent> rows = [];

    public void Add(DeviceStateEvent row) => rows.Add(row);

    public async Task WriteAsync(ReeveDbContext database, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var ordered = rows.OrderBy(row => row.OccurredAtUtc).ThenBy(row => row.Id).ToArray();
        await database.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO telemetry.device_state_events
                ("Id", logical_device_id, "OccurredAtUtc", "StateProperty", "PreviousValue", "NewValue", "EventSource")
            SELECT * FROM unnest(@id, @device, @occurred, @property, @previous, @new, @source)
            ON CONFLICT ("OccurredAtUtc", "Id") DO NOTHING
            """,
            [
                Column("id", NpgsqlDbType.Uuid, ordered.Select(row => row.Id).ToArray()),
                Column("device", NpgsqlDbType.Uuid, ordered.Select(row => row.LogicalDeviceId).ToArray()),
                Column("occurred", NpgsqlDbType.TimestampTz, ordered.Select(row => row.OccurredAtUtc).ToArray()),
                Column("property", NpgsqlDbType.Text, ordered.Select(row => row.StateProperty).ToArray()),
                Column("previous", NpgsqlDbType.Text, ordered.Select(row => row.PreviousValue).ToArray()),
                Column("new", NpgsqlDbType.Text, ordered.Select(row => row.NewValue).ToArray()),
                Column("source", NpgsqlDbType.Text, ordered.Select(row => row.EventSource).ToArray()),
            ],
            cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlParameter Column(string name, NpgsqlDbType elementType, object values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values };
}
