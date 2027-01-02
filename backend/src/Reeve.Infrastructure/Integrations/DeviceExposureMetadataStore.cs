using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Application.Integrations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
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

public sealed class SqlDeviceExposureMetadataStore(ReeveDbContext db) : IDeviceExposureMetadataStore
{
    private const string HostEntry = "(e.key = '" + DeviceExposureMetadataKeys.ExposedKey + "' OR starts_with(e.key, '" + DeviceExposureMetadataKeys.HostKeyPrefix + "'))";

    private const string KeptOfStored = $"(SELECT jsonb_object_agg(e.key, e.value) FROM jsonb_each(t.metadata_json) AS e WHERE {HostEntry})";
    private const string KeptOfRemoved = $"(SELECT jsonb_object_agg(e.key, e.value) FROM jsonb_each(r.metadata_json) AS e WHERE {HostEntry})";
    private const string StoredHasPluginKey = $"EXISTS (SELECT 1 FROM jsonb_each(t.metadata_json) AS e WHERE NOT {HostEntry})";

    public async Task<JsonDocument> SetKeyAsync(Guid logicalDeviceId, Guid owningPluginInstanceId, string key, string? valueJson, DateTimeOffset now, CancellationToken ct)
    {
        const string Current = "COALESCE(t.metadata_json, jsonb_build_object())";
        var sql = valueJson is null
            ? $$"""
              INSERT INTO integration.device_cloud_exposure AS t (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
              SELECT {0}, p."Id", jsonb_build_object(), {2} FROM integration.plugin_instances AS p WHERE p."Id" = {1} FOR KEY SHARE
              ON CONFLICT (logical_device_id) DO UPDATE
              SET metadata_json = {{Current}} - {3}::text, updated_at_utc = EXCLUDED.updated_at_utc
              RETURNING t.metadata_json::text AS "Value"
              """
            : $$"""
              INSERT INTO integration.device_cloud_exposure AS t (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
              SELECT {0}, p."Id", jsonb_build_object({3}::text, {4}::jsonb), {2} FROM integration.plugin_instances AS p WHERE p."Id" = {1} FOR KEY SHARE
              ON CONFLICT (logical_device_id) DO UPDATE
              SET metadata_json = {{Current}} || EXCLUDED.metadata_json, updated_at_utc = EXCLUDED.updated_at_utc
              RETURNING t.metadata_json::text AS "Value"
              """;
        object[] arguments = valueJson is null
            ? [logicalDeviceId, owningPluginInstanceId, now.UtcDateTime, key]
            : [logicalDeviceId, owningPluginInstanceId, now.UtcDateTime, key, valueJson];
        var persisted = await db.WritingAsync(Exposure(logicalDeviceId), () => db.Database.SqlQueryRaw<string>(sql, arguments).ToListAsync(ct))
            .ConfigureAwait(false);
        return persisted is [var blob]
            ? JsonDocument.Parse(blob)
            : throw new IntegrationConfigurationException("The plugin instance of this device was removed. Try again.");
    }

    public async Task ReplacePluginKeysAsync(Guid logicalDeviceId, Guid pluginInstanceId, string? pluginMetadataJson, DateTimeOffset now, CancellationToken ct)
    {
        const string Sql = $$"""
            INSERT INTO integration.device_cloud_exposure AS t (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
            SELECT {0}, p."Id", {2}::jsonb, {3} FROM integration.plugin_instances AS p WHERE p."Id" = {1} FOR KEY SHARE
            ON CONFLICT (logical_device_id) DO UPDATE
            SET plugin_instance_id = EXCLUDED.plugin_instance_id,
                updated_at_utc = EXCLUDED.updated_at_utc,
                metadata_json = NULLIF(
                    COALESCE({{KeptOfStored}}, jsonb_build_object()) || COALESCE(EXCLUDED.metadata_json, jsonb_build_object()),
                    CASE WHEN EXCLUDED.metadata_json IS NULL THEN jsonb_build_object() END)
            """;
        await db.WritingAsync(Exposure(logicalDeviceId), () => db.Database.ExecuteSqlRawAsync(
            Sql, [logicalDeviceId, pluginInstanceId, pluginMetadataJson!, now.UtcDateTime], ct)).ConfigureAwait(false);
    }

    public async Task<bool> ClearPluginKeysAsync(Guid logicalDeviceId, DateTimeOffset now, CancellationToken ct)
    {
        const string Sql = $$"""
            WITH removed AS (
                DELETE FROM integration.device_cloud_exposure AS t
                WHERE t.logical_device_id = {0}
                  AND ({{StoredHasPluginKey}} OR {{KeptOfStored}} IS NULL)
                RETURNING t.logical_device_id, t.plugin_instance_id, t.metadata_json
            ), kept AS (
                INSERT INTO integration.device_cloud_exposure (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
                SELECT r.logical_device_id, r.plugin_instance_id, {{KeptOfRemoved}}, {1}
                FROM removed AS r
                WHERE {{KeptOfRemoved}} IS NOT NULL
                RETURNING 1
            )
            SELECT count(*) AS "Value" FROM removed
            """;
        var removed = await db.WritingAsync(
            Exposure(logicalDeviceId), () => db.Database.SqlQueryRaw<long>(Sql, logicalDeviceId, now.UtcDateTime).ToListAsync(ct))
            .ConfigureAwait(false);
        return removed[0] > 0;
    }

    public static async Task ReleasePluginInstanceAsync(
        ReeveDbContext db, Guid pluginInstanceId, DateTimeOffset now, CancellationToken ct)
    {
        const string Sql = $$"""
            WITH removed AS (
                DELETE FROM integration.device_cloud_exposure AS t
                WHERE t.plugin_instance_id = {0}
                RETURNING t.logical_device_id, t.metadata_json
            ), present AS MATERIALIZED (
                SELECT p."Id" FROM integration.plugin_instances AS p
                WHERE p."Id" <> {0} AND p."Id" IN (
                    SELECT s."PluginInstanceId" FROM core.device_sources AS s
                    JOIN removed AS r ON r.logical_device_id = s."LogicalDeviceId")
                FOR KEY SHARE
            )
            INSERT INTO integration.device_cloud_exposure (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc)
            SELECT r.logical_device_id, o.owner_id, {{KeptOfRemoved}}, {1}
            FROM removed AS r
            JOIN (SELECT DISTINCT ON (s."LogicalDeviceId") s."LogicalDeviceId" AS device_id, s."PluginInstanceId" AS owner_id
                  FROM core.device_sources AS s
                  JOIN present AS p ON p."Id" = s."PluginInstanceId"
                  WHERE s."LogicalDeviceId" IS NOT NULL
                  ORDER BY s."LogicalDeviceId", s."Priority", s."Id") AS o ON o.device_id = r.logical_device_id
            WHERE {{KeptOfRemoved}} IS NOT NULL
            """;
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Releasing an instance's exposure runs inside the removal's transaction.");
        }

        await db.WritingAsync(Exposure(null), () => db.Database.ExecuteSqlRawAsync(Sql, [pluginInstanceId, now.UtcDateTime], ct))
            .ConfigureAwait(false);

        var rewritten = db.ChangeTracker.Entries<DeviceCloudExposure>()
            .Where(entry => entry.State != EntityState.Deleted
                && entry.Entity.PluginInstanceId == pluginInstanceId)
            .ToList();
        foreach (var entry in rewritten)
        {
            entry.State = EntityState.Detached;
        }
    }

    private static ChangeSet Exposure(Guid? logicalDeviceId) =>
        ChangeSet.Of(ConfigGroup.Matter).With(new Change(ChangeKind.MatterExposure, logicalDeviceId));
}
