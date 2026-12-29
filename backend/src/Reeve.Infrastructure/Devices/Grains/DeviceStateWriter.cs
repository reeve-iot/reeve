using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NpgsqlTypes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.WriteBehind;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed partial class DeviceStateWriter(IServiceScopeFactory scopes, TimeProvider time, ILogger<DeviceStateWriter> logger)
    : WriteBehindQueue<(Guid SourceId, Guid LogicalDeviceId), DeviceStateRow>(time)
{
    private const string WriteSql = """
        WITH reported AS (
            SELECT * FROM unnest(@source, @device, @raw, @typed, @captured, @observed, @version)
                AS r(device_source_id, logical_device_id, raw_payload_json, typed_state_json, captured_at, observed_at, state_version)
        ), owned AS (
            SELECT reported.* FROM reported
            JOIN core.device_sources source
              ON source."Id" = reported.device_source_id AND source."LogicalDeviceId" = reported.logical_device_id
        ), written AS (
            INSERT INTO core.device_current_states
                (device_source_id, raw_payload_json, typed_state_json, "CapturedAtUtc", "LastSeenAtUtc", source_observed_at_utc, state_version)
            SELECT device_source_id, raw_payload_json, typed_state_json, captured_at, captured_at, observed_at, state_version
            FROM owned
            ORDER BY device_source_id
                ON CONFLICT (device_source_id) DO UPDATE SET
                raw_payload_json = EXCLUDED.raw_payload_json,
                typed_state_json = EXCLUDED.typed_state_json,
                "CapturedAtUtc" = EXCLUDED."CapturedAtUtc",
                "LastSeenAtUtc" = GREATEST(core.device_current_states."LastSeenAtUtc", EXCLUDED."LastSeenAtUtc"),
                source_observed_at_utc = EXCLUDED.source_observed_at_utc,
                state_version = EXCLUDED.state_version
            WHERE EXCLUDED.state_version > core.device_current_states.state_version
            RETURNING device_source_id
        )
        SELECT owned.device_source_id AS "SourceId", owned.logical_device_id AS "LogicalDeviceId",
            written.device_source_id IS NOT NULL AS "Written"
        FROM owned
        LEFT JOIN written ON written.device_source_id = owned.device_source_id
        """;

    public UnwrittenDeviceStates Unwritten() => new(UnwrittenRows());

    protected override (Guid SourceId, Guid LogicalDeviceId) KeyOf(DeviceStateRow row) => (row.SourceId, row.LogicalDeviceId);

    protected override long VersionOf(DeviceStateRow row) => row.StateVersion;

    protected override async Task<IReadOnlyDictionary<(Guid SourceId, Guid LogicalDeviceId), WriteBehindResult>> StoreAsync(
        IReadOnlyList<DeviceStateRow> rows, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        object[] parameters =
        [
            ArrayParameter("source", NpgsqlDbType.Uuid, rows.Select(row => row.SourceId).ToArray()),
            ArrayParameter("device", NpgsqlDbType.Uuid, rows.Select(row => row.LogicalDeviceId).ToArray()),
            ArrayParameter("raw", NpgsqlDbType.Jsonb, rows.Select(row => row.RawPayloadJson).ToArray()),
            ArrayParameter("typed", NpgsqlDbType.Jsonb, rows.Select(row => row.TypedStateJson).ToArray()),
            ArrayParameter("captured", NpgsqlDbType.TimestampTz, rows.Select(row => row.CapturedAtUtc.ToUniversalTime()).ToArray()),
            ArrayParameter("observed", NpgsqlDbType.TimestampTz, rows.Select(row => row.ObservedAtUtc?.ToUniversalTime()).ToArray()),
            ArrayParameter("version", NpgsqlDbType.Bigint, rows.Select(row => row.StateVersion).ToArray()),
        ];
        var outcomes = await database.Database.SqlQueryRaw<WriteOutcome>(WriteSql, parameters)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return outcomes.ToDictionary(
            outcome => (outcome.SourceId, outcome.LogicalDeviceId),
            outcome => outcome.Written ? WriteBehindResult.Written : WriteBehindResult.Refused);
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
