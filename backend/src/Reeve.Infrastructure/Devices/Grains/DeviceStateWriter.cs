using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed partial class DeviceStateWriter(IServiceScopeFactory scopes, TimeProvider time, ILogger<DeviceStateWriter> logger)
    : HeldRowWriter<(Guid SourceId, Guid LogicalDeviceId), DeviceStateRow>(time)
{
    private const string WriteStatesSql = """
        WITH reported AS (
            SELECT * FROM unnest(@source, @device, @raw, @typed, @captured, @observed, @version)
                AS r(device_source_id, logical_device_id, raw_payload_json, typed_state_json, captured_at, observed_at, state_version)
        ), owned AS (
            SELECT reported.* FROM reported
            JOIN core.device_sources source
              ON source."Id" = reported.device_source_id AND source."LogicalDeviceId" = reported.logical_device_id
        ), written AS (
            INSERT INTO core.device_last_reports
                (device_source_id, captured_at_utc, last_seen_at_utc, source_observed_at_utc, state_version)
            SELECT device_source_id, captured_at, captured_at, observed_at, state_version
            FROM owned
            ORDER BY device_source_id
                ON CONFLICT (device_source_id) DO UPDATE SET
                captured_at_utc = EXCLUDED.captured_at_utc,
                last_seen_at_utc = GREATEST(core.device_last_reports.last_seen_at_utc, EXCLUDED.last_seen_at_utc),
                source_observed_at_utc = EXCLUDED.source_observed_at_utc,
                state_version = EXCLUDED.state_version
            WHERE EXCLUDED.state_version > core.device_last_reports.state_version
            RETURNING device_source_id
        ), states AS (
            INSERT INTO core.device_current_states (device_source_id, raw_payload_json, typed_state_json)
            SELECT owned.device_source_id, owned.raw_payload_json, owned.typed_state_json
            FROM owned
            WHERE (owned.device_source_id IN (SELECT device_source_id FROM written)) IS TRUE
            ORDER BY owned.device_source_id
                ON CONFLICT (device_source_id) DO UPDATE SET
                raw_payload_json = EXCLUDED.raw_payload_json,
                typed_state_json = EXCLUDED.typed_state_json
        )
        SELECT owned.device_source_id AS "SourceId", owned.logical_device_id AS "LogicalDeviceId",
            owned.device_source_id IN (SELECT device_source_id FROM written) AS "Written"
        FROM owned
        """;

    private const string WriteRepeatsSql = """
        UPDATE core.device_last_reports last SET
            captured_at_utc = reported.captured_at,
            last_seen_at_utc = GREATEST(last.last_seen_at_utc, reported.captured_at),
            source_observed_at_utc = reported.observed_at,
            state_version = reported.state_version
        FROM unnest(@source, @device, @captured, @observed, @version)
            AS reported(device_source_id, logical_device_id, captured_at, observed_at, state_version)
        JOIN core.device_sources source
          ON source."Id" = reported.device_source_id AND source."LogicalDeviceId" = reported.logical_device_id
        WHERE last.device_source_id = reported.device_source_id AND reported.state_version >= last.state_version
        RETURNING reported.device_source_id AS "SourceId", reported.logical_device_id AS "LogicalDeviceId", true AS "Written"
        """;

    public UnwrittenDeviceStates Unwritten() => new(UnwrittenRows());

    protected override (Guid SourceId, Guid LogicalDeviceId) KeyOf(DeviceStateRow row) => (row.SourceId, row.LogicalDeviceId);

    protected override long VersionOf(DeviceStateRow row) => row.StateVersion;

    protected override async Task<IReadOnlyDictionary<(Guid SourceId, Guid LogicalDeviceId), HeldRowResult>> StoreAsync(
        IReadOnlyList<HeldRow<DeviceStateRow>> rows, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repeated = rows.Where(row => row.ValueStored).Select(row => row.Row).ToArray();
        var outcomes = (await WriteAsync(database, WriteRepeatsSql, repeated, [], cancellationToken).ConfigureAwait(false))
            .ToDictionary(outcome => (outcome.SourceId, outcome.LogicalDeviceId), _ => HeldRowResult.Written);
        var full = rows.Select(row => row.Row).Where(row => !outcomes.ContainsKey(KeyOf(row))).ToArray();
        var states = await WriteAsync(
            database, WriteStatesSql, full,
            [
                ArrayParameter("raw", NpgsqlDbType.Jsonb, full.Select(row => row.RawPayloadJson).ToArray()),
                ArrayParameter("typed", NpgsqlDbType.Jsonb, full.Select(row => row.TypedStateJson).ToArray()),
            ],
            cancellationToken).ConfigureAwait(false);
        foreach (var state in states)
        {
            outcomes.Add((state.SourceId, state.LogicalDeviceId), state.Written ? HeldRowResult.Written : HeldRowResult.Refused);
        }

        return outcomes;
    }

    private static async Task<IReadOnlyList<WriteOutcome>> WriteAsync(
        ReeveDbContext database, string sql, DeviceStateRow[] rows, NpgsqlParameter[] values, CancellationToken cancellationToken)
    {
        if (rows.Length == 0)
        {
            return [];
        }

        object[] parameters =
        [
            ArrayParameter("source", NpgsqlDbType.Uuid, rows.Select(row => row.SourceId).ToArray()),
            ArrayParameter("device", NpgsqlDbType.Uuid, rows.Select(row => row.LogicalDeviceId).ToArray()),
            ArrayParameter("captured", NpgsqlDbType.TimestampTz, rows.Select(row => row.CapturedAtUtc.ToUniversalTime()).ToArray()),
            ArrayParameter("observed", NpgsqlDbType.TimestampTz, rows.Select(row => row.ObservedAtUtc?.ToUniversalTime()).ToArray()),
            ArrayParameter("version", NpgsqlDbType.Bigint, rows.Select(row => row.StateVersion).ToArray()),
            .. values,
        ];
        return await database.Database.SqlQueryRaw<WriteOutcome>(sql, parameters).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override void OnNotNewer(DeviceStateRow row) => LogNotNewer(logger, row.SourceId, row.LogicalDeviceId, row.StateVersion);

    protected override void OnRefused(DeviceStateRow row) => LogRefused(logger, row.SourceId, row.LogicalDeviceId, row.StateVersion);

    protected override void OnRejected(DeviceStateRow row, Exception exception) =>
        LogRejected(logger, exception, row.SourceId, row.LogicalDeviceId);

    protected override void OnGone(DeviceStateRow row) => LogLeftDevice(logger, row.SourceId, row.LogicalDeviceId);

    protected override void OnWriteFailed(Exception exception) => LogWriteFailed(logger, exception);

    protected override void OnWritingAgain() => LogWritingAgain(logger);

    protected override void OnNotStoredAtStop(Exception exception, int count) => LogNotStoredAtStop(logger, exception, count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of source {SourceId} of device {DeviceId} with version {Version} was refused by the stored version.")]
    private static partial void LogRefused(ILogger logger, Guid sourceId, Guid deviceId, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of source {SourceId} of device {DeviceId} with version {Version} is not newer than the one already held.")]
    private static partial void LogNotNewer(ILogger logger, Guid sourceId, Guid deviceId, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A state of source {SourceId} of device {DeviceId} was dropped: the database rejected it.")]
    private static partial void LogRejected(ILogger logger, Exception exception, Guid sourceId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A state of source {SourceId} was dropped: the source no longer belongs to device {DeviceId}.")]
    private static partial void LogLeftDevice(ILogger logger, Guid sourceId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing device states failed; they are held and tried again.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Storing device states works again.")]
    private static partial void LogWritingAgain(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} device state(s) were not stored before the replica stopped.")]
    private static partial void LogNotStoredAtStop(ILogger logger, Exception exception, int count);

    private sealed record WriteOutcome(Guid SourceId, Guid LogicalDeviceId, bool Written);
}
