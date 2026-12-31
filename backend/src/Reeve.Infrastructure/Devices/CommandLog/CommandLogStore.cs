using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.CommandLog;

internal sealed class CommandLogStore(IServiceScopeFactory scopes) : ICommandLogStore
{
    private const string WriteSql = """
        WITH queued AS (
            SELECT * FROM unnest(@id, @device, @source, @user, @name, @payload, @status, @reason, @created, @completed)
                AS q(id, device_id, source_id, user_id, command_name, payload_json, status, failure_reason, created_at, completed_at)
        ), devices AS (
            SELECT "Id" FROM core.logical_devices WHERE "Id" = ANY(@device) ORDER BY "Id" FOR KEY SHARE
        ), sources AS (
            SELECT "Id" FROM core.device_sources WHERE "Id" = ANY(@source) ORDER BY "Id" FOR KEY SHARE
        )
        INSERT INTO core.device_command_logs
            ("Id", logical_device_id, device_source_id, "RequestedByUserId", "CommandName", "PayloadJson", "Status",
             "FailureReason", "CreatedAtUtc", "CompletedAtUtc")
        SELECT queued.id, queued.device_id, sources."Id", queued.user_id, queued.command_name, queued.payload_json, queued.status,
            queued.failure_reason, queued.created_at, queued.completed_at
        FROM queued
        JOIN devices ON devices."Id" = queued.device_id
        LEFT JOIN sources ON sources."Id" = queued.source_id
        ON CONFLICT ("Id") DO NOTHING
        """;

    public async Task StoreAsync(IReadOnlyList<DeviceCommandLog> rows, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        object[] parameters =
        [
            ArrayParameter("id", NpgsqlDbType.Uuid, rows.Select(row => row.Id).ToArray()),
            ArrayParameter("device", NpgsqlDbType.Uuid, rows.Select(row => row.LogicalDeviceId).ToArray()),
            ArrayParameter("source", NpgsqlDbType.Uuid, rows.Select(row => row.DeviceSourceId).ToArray()),
            ArrayParameter("user", NpgsqlDbType.Uuid, rows.Select(row => row.RequestedByUserId).ToArray()),
            ArrayParameter("name", NpgsqlDbType.Text, rows.Select(row => row.CommandName).ToArray()),
            ArrayParameter("payload", NpgsqlDbType.Jsonb, rows.Select(row => row.PayloadJson).ToArray()),
            ArrayParameter("status", NpgsqlDbType.Integer, rows.Select(row => (int)row.Status).ToArray()),
            ArrayParameter("reason", NpgsqlDbType.Text, rows.Select(row => row.FailureReason).ToArray()),
            ArrayParameter("created", NpgsqlDbType.TimestampTz, rows.Select(row => row.CreatedAtUtc.ToUniversalTime()).ToArray()),
            ArrayParameter("completed", NpgsqlDbType.TimestampTz, rows.Select(row => row.CompletedAtUtc?.ToUniversalTime()).ToArray()),
        ];
        await database.Database.ExecuteSqlRawAsync(WriteSql, parameters, cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlParameter ArrayParameter(string name, NpgsqlDbType elementType, object values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values };
}
