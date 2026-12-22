using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class DeviceCurrentStateUpsert
{
    private const string CurrentStateUpsertStatement = """
        INSERT INTO core.device_current_states
            (device_source_id, raw_payload_json, typed_state_json, "CapturedAtUtc", "LastSeenAtUtc", source_observed_at_utc, state_version)
        SELECT @device_source_id, @raw_payload_json, @typed_state_json, @captured_at, @captured_at, @source_observed_at, 1
        FROM core.device_sources source
        WHERE source."Id" = @device_source_id AND source."LogicalDeviceId" = @logical_device_id
            ON CONFLICT (device_source_id) DO UPDATE SET
            raw_payload_json = EXCLUDED.raw_payload_json,
            typed_state_json = EXCLUDED.typed_state_json,
            "CapturedAtUtc" = EXCLUDED."CapturedAtUtc",
            "LastSeenAtUtc" = EXCLUDED."LastSeenAtUtc",
            source_observed_at_utc = EXCLUDED.source_observed_at_utc,
            state_version = core.device_current_states.state_version + 1
        WHERE core.device_current_states.source_observed_at_utc IS NULL
           OR EXCLUDED.source_observed_at_utc IS NULL
           OR EXCLUDED.source_observed_at_utc >= core.device_current_states.source_observed_at_utc
        """;
    private const string CurrentStateUpsertSql = CurrentStateUpsertStatement + """

        RETURNING state_version AS "StateVersion",
            old.typed_state_json::text AS "OldTypedStateJson"
        """;
    internal const string CurrentStateUpsertCameraSql = CurrentStateUpsertStatement + """

        RETURNING state_version AS "StateVersion",
            old.typed_state_json::text AS "OldTypedStateJson",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'pan') = 'number' THEN (old.typed_state_json ->> 'pan')::double precision END AS "OldPan",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'tilt') = 'number' THEN (old.typed_state_json ->> 'tilt')::double precision END AS "OldTilt",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'zoom') = 'number' THEN (old.typed_state_json ->> 'zoom')::double precision END AS "OldZoom",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'ptzPreset') = 'string' THEN old.typed_state_json ->> 'ptzPreset' END AS "OldPtzPreset",
            CASE WHEN jsonb_typeof(old.typed_state_json -> 'ptzMoving') = 'boolean' THEN (old.typed_state_json ->> 'ptzMoving')::boolean END AS "OldPtzMoving",
            old.typed_state_json IS NOT NULL AS "OldHadState"
        """;

    internal static async Task<StateUpsert> UpsertCurrentStateAsync(
        ReeveDbContext dbContext,
        PluginDeviceRuntimeResolution resolution,
        DeviceIngestView device,
        DeviceStateUpdate update,
        StorableState storable,
        DateTimeOffset? sourceObservedAtUtc,
        CancellationToken cancellationToken)
    {
        var upsertParameters = new object[]
        {
            new Npgsql.NpgsqlParameter("device_source_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = resolution.DeviceSourceId },
            new Npgsql.NpgsqlParameter("logical_device_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = resolution.LogicalDeviceId },
            new Npgsql.NpgsqlParameter("raw_payload_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)storable.RawForDb ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("typed_state_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)storable.TypedStateJson ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("captured_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = update.CapturedAtUtc },
            new Npgsql.NpgsqlParameter("source_observed_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)sourceObservedAtUtc ?? DBNull.Value },
        };
        try
        {
            if (MotionGateDecision.IsCameraType(device.DeviceType) && update.CanonicalState is Reeve.Contracts.Devices.Canonical.CameraDevice)
            {
                var replacedCamera = (await dbContext.Database.SqlQueryRaw<CameraStateUpsertResult>(CurrentStateUpsertCameraSql, upsertParameters)
                    .ToListAsync(cancellationToken)).FirstOrDefault();
                return new StateUpsert(replacedCamera?.StateVersion ?? 0, replacedCamera?.OldTypedStateJson, replacedCamera);
            }

            var replaced = (await dbContext.Database.SqlQueryRaw<StateUpsertResult>(CurrentStateUpsertSql, upsertParameters)
                .ToListAsync(cancellationToken)).FirstOrDefault();
            return new StateUpsert(replaced?.StateVersion ?? 0, replaced?.OldTypedStateJson, ReplacedPtz: null);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return new StateUpsert(StateVersion: -1, ReplacedTypedStateJson: null, ReplacedPtz: null);
        }
    }

    internal static Task<bool> SourceBelongsToAsync(
        ReeveDbContext dbContext,
        PluginDeviceRuntimeResolution resolution,
        CancellationToken cancellationToken) =>
        dbContext.DeviceSources.AnyAsync(
            s => s.Id == resolution.DeviceSourceId && EF.Property<Guid?>(s, "LogicalDeviceId") == resolution.LogicalDeviceId,
            cancellationToken);

    internal static Task<bool> IsMovingAsync(ReeveDbContext dbContext, Guid deviceSourceId, CancellationToken cancellationToken) =>
        dbContext.DeviceCurrentStates.AnyAsync(
            state => state.DeviceSourceId == deviceSourceId && state.TypedStateJson!.RootElement.GetProperty("motion").GetString() == "true",
            cancellationToken);

    internal sealed record StorableState(string? RawForDb, JsonElement? StateElement, string? TypedStateJson);

    internal sealed record StateUpsert(long StateVersion, string? ReplacedTypedStateJson, CameraStateUpsertResult? ReplacedPtz);
}
