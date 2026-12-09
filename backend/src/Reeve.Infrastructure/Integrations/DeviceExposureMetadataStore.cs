using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations;

public static class DeviceExposureMetadataKeys
{
    public const string ExposedKey = "isExposed";

    public const string HostKeyPrefix = "matterBridge";

    public static bool IsHostOwned(string key) => key.StartsWith(HostKeyPrefix, StringComparison.Ordinal);

    public static bool SurvivesPluginRemoval(string key) => key == ExposedKey || IsHostOwned(key);

    public const string WrappedDocumentKey = "$document";

    public static string? ForPluginWrite(JsonDocument? metadata)
    {
        if (metadata is null || metadata.RootElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            if (metadata.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in metadata.RootElement.EnumerateObject())
                {
                    if (!SurvivesPluginRemoval(property.Name) && property.Name != WrappedDocumentKey)
                    {
                        property.WriteTo(writer);
                    }
                }
            }
            else
            {
                writer.WritePropertyName(WrappedDocumentKey);
                metadata.RootElement.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    public static JsonDocument? ForPluginRead(JsonDocument? stored)
    {
        if (stored is { RootElement: { ValueKind: JsonValueKind.Object } root }
            && root.TryGetProperty(WrappedDocumentKey, out var wrapped)
            && root.EnumerateObject().All(p => p.Name == WrappedDocumentKey || SurvivesPluginRemoval(p.Name)))
        {
            var unwrapped = JsonDocument.Parse(wrapped.GetRawText());
            stored.Dispose();
            return unwrapped;
        }
        return stored;
    }
}

public interface IDeviceExposureMetadataStore
{
    Task<JsonDocument> SetKeyAsync(Guid logicalDeviceId, Guid owningPluginInstanceId, string key, string? valueJson, DateTimeOffset now, CancellationToken ct);

    Task ReplacePluginKeysAsync(Guid logicalDeviceId, Guid pluginInstanceId, string? pluginMetadataJson, DateTimeOffset now, CancellationToken ct);

    Task<bool> ClearPluginKeysAsync(Guid logicalDeviceId, DateTimeOffset now, CancellationToken ct);
}

public sealed class SqlDeviceExposureMetadataStore(ReeveDbContext db, IChangeLog changeLog) : IDeviceExposureMetadataStore
{
    private const string MetadataJsonColumn = "r.metadata_json";
    private const string HostEntry = "(e.key = '" + DeviceExposureMetadataKeys.ExposedKey + "' OR starts_with(e.key, '" + DeviceExposureMetadataKeys.HostKeyPrefix + "'))";

    private static string KeptOf(string column) => $"(SELECT jsonb_object_agg(e.key, e.value) FROM jsonb_each({column}) AS e WHERE {HostEntry})";

    private static string HasPluginKey(string column) => $"EXISTS (SELECT 1 FROM jsonb_each({column}) AS e WHERE NOT {HostEntry})";

    public async Task<JsonDocument> SetKeyAsync(Guid logicalDeviceId, Guid owningPluginInstanceId, string key, string? valueJson, DateTimeOffset now, CancellationToken ct)
    {
        const string Current = "COALESCE(t.metadata_json, jsonb_build_object())";
        var sql = valueJson is null
            ? $$"""
              INSERT INTO integration.device_cloud_exposure AS t (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
              VALUES ({0}, {1}, jsonb_build_object(), {2})
              ON CONFLICT (logical_device_id) DO UPDATE
              SET metadata_json = {{Current}} - {3}::text, updated_at_utc = EXCLUDED.updated_at_utc
              RETURNING t.metadata_json::text AS "Value"
              """
            : $$"""
              INSERT INTO integration.device_cloud_exposure AS t (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
              VALUES ({0}, {1}, jsonb_build_object({3}::text, {4}::jsonb), {2})
              ON CONFLICT (logical_device_id) DO UPDATE
              SET metadata_json = {{Current}} || EXCLUDED.metadata_json, updated_at_utc = EXCLUDED.updated_at_utc
              RETURNING t.metadata_json::text AS "Value"
              """;
        await using var write = await ConfigWrite.BeginAsync(db, ct);
        object[] arguments = valueJson is null
            ? [logicalDeviceId, owningPluginInstanceId, now.UtcDateTime, key]
            : [logicalDeviceId, owningPluginInstanceId, now.UtcDateTime, key, valueJson];
        var persisted = await db.Database.SqlQueryRaw<string>(sql, arguments).ToListAsync(ct).ConfigureAwait(false);
        await write.CompleteAsync(changeLog, [Entry(logicalDeviceId)], ct);
        return JsonDocument.Parse(persisted[0]);
    }

    public async Task ReplacePluginKeysAsync(Guid logicalDeviceId, Guid pluginInstanceId, string? pluginMetadataJson, DateTimeOffset now, CancellationToken ct)
    {
        var sql = $$"""
            INSERT INTO integration.device_cloud_exposure AS t (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
            VALUES ({0}, {1}, {2}::jsonb, {3})
            ON CONFLICT (logical_device_id) DO UPDATE
            SET plugin_instance_id = EXCLUDED.plugin_instance_id,
                updated_at_utc = EXCLUDED.updated_at_utc,
                metadata_json = NULLIF(
                    COALESCE({{KeptOf("t.metadata_json")}}, jsonb_build_object()) || COALESCE(EXCLUDED.metadata_json, jsonb_build_object()),
                    CASE WHEN EXCLUDED.metadata_json IS NULL THEN jsonb_build_object() END)
            """;
        await using var write = await ConfigWrite.BeginAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync(sql, [logicalDeviceId, pluginInstanceId, pluginMetadataJson!, now.UtcDateTime], ct).ConfigureAwait(false);
        await write.CompleteAsync(changeLog, [Entry(logicalDeviceId)], ct);
    }

    public async Task<bool> ClearPluginKeysAsync(Guid logicalDeviceId, DateTimeOffset now, CancellationToken ct)
    {
        var sql = $$"""
            WITH removed AS (
                DELETE FROM integration.device_cloud_exposure AS t
                WHERE t.logical_device_id = {0}
                  AND ({{HasPluginKey("t.metadata_json")}} OR {{KeptOf("t.metadata_json")}} IS NULL)
                RETURNING t.logical_device_id, t.plugin_instance_id, t.metadata_json
            ), kept AS (
                INSERT INTO integration.device_cloud_exposure (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
                SELECT r.logical_device_id, r.plugin_instance_id, {{KeptOf(MetadataJsonColumn)}}, {1}
                FROM removed AS r
                WHERE {{KeptOf(MetadataJsonColumn)}} IS NOT NULL
                RETURNING 1
            )
            SELECT count(*) AS "Value" FROM removed
            """;
        await using var write = await ConfigWrite.BeginAsync(db, ct);
        var removed = (await db.Database.SqlQueryRaw<long>(sql, logicalDeviceId, now.UtcDateTime).ToListAsync(ct).ConfigureAwait(false))[0] > 0;
        await write.CompleteAsync(changeLog, removed ? [Entry(logicalDeviceId)] : [], ct);
        return removed;
    }

    private static ChangeEntry Entry(Guid logicalDeviceId) => new("matter_bridge", logicalDeviceId.ToString());

    public static async Task<IReadOnlyList<Guid>> ReleasePluginInstanceAsync(
        ReeveDbContext db, Guid pluginInstanceId, IReadOnlyCollection<Guid> devicesBeingDeleted, DateTimeOffset now, CancellationToken ct)
    {
        var skipped = devicesBeingDeleted.ToArray();
        // The removed devices go back to the caller, whose one append precedes its commit.
        var sql = $$"""
            WITH removed AS (
                DELETE FROM integration.device_cloud_exposure AS t
                WHERE t.plugin_instance_id = {0} AND t.logical_device_id <> ALL({1})
                RETURNING t.logical_device_id, t.metadata_json
            ), moved AS (
                INSERT INTO integration.device_cloud_exposure (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
                SELECT r.logical_device_id, o.owner_id, {{KeptOf(MetadataJsonColumn)}}, {2}
                FROM removed AS r
                JOIN (SELECT DISTINCT ON (s."LogicalDeviceId") s."LogicalDeviceId" AS device_id, s."PluginInstanceId" AS owner_id
                      FROM core.device_sources AS s
                      JOIN integration.plugin_instances AS p ON p."Id" = s."PluginInstanceId"
                      WHERE s."PluginInstanceId" <> {0} AND s."LogicalDeviceId" IS NOT NULL
                      ORDER BY s."LogicalDeviceId", s."Priority", s."Id") AS o ON o.device_id = r.logical_device_id
                WHERE {{KeptOf(MetadataJsonColumn)}} IS NOT NULL
                RETURNING 1
            )
            SELECT logical_device_id AS "Value" FROM removed
            """;
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Releasing an instance's exposure runs inside the removal's transaction.");
        }

        var released = await db.Database.SqlQueryRaw<Guid>(sql, pluginInstanceId, skipped, now.UtcDateTime).ToListAsync(ct).ConfigureAwait(false);

        var rewritten = db.ChangeTracker.Entries<DeviceCloudExposure>()
            .Where(entry => entry.State != EntityState.Deleted
                && entry.Entity.PluginInstanceId == pluginInstanceId
                && !skipped.Contains(entry.Entity.LogicalDeviceId))
            .ToList();
        foreach (var entry in rewritten)
        {
            entry.State = EntityState.Detached;
        }

        return released;
    }
}
