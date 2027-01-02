using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;

internal static class MatterBridgeStateLoader
{
    private const string DescriptorsOfExposedDevices = """
        SELECT state.device_source_id AS "SourceId", md5(state.capability_descriptor_json::text) AS "DescriptorHash"
        FROM integration.device_cloud_exposure AS exposure
        JOIN core.device_sources AS source ON source."LogicalDeviceId" = exposure.logical_device_id
        JOIN core.device_current_states AS state ON state.device_source_id = source."Id"
        WHERE exposure.metadata_json -> 'isExposed' = 'true'::jsonb
        ORDER BY state.device_source_id
        """;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal static ConfigParts<ReeveDbContext, MatterBridgeRows> Parts { get; } = new(
        new MatterBridgeRows(null, [], []),
        new([typeof(IntegrationSetting)], async (db, rows, ct) => rows with { Options = await ReadOptionsAsync(db, ct).ConfigureAwait(false) }),
        new([typeof(DeviceCloudExposure)], async (db, rows, ct) => rows with { Devices = await ReadDevicesAsync(db, ct).ConfigureAwait(false) }),
        new(
            [typeof(Scene), typeof(SceneBridgeExposure)],
            async (db, rows, ct) => rows with { Scenes = await ReadScenesAsync(db, ct).ConfigureAwait(false) }),
        new([typeof(DeviceAreaLabel)], async (db, rows, ct) => rows with { AreaLabels = await ReadAreaLabelsAsync(db, ct).ConfigureAwait(false) }),
        new(
            [typeof(DeviceCloudExposure), typeof(DeviceSource), typeof(DeviceCurrentState)],
            async (db, rows, ct) => rows with
            {
                Descriptors = await db.Database.SqlQueryRaw<MatterDescriptorRow>(DescriptorsOfExposedDevices)
                    .ToListAsync(ct).ConfigureAwait(false),
            }));

    internal static Task<MatterBridgeRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        Parts.ReadAsync(db, null, null, cancellationToken);

    private static async Task<MatterBridgeOptions?> ReadOptionsAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var optionsRow = await db.IntegrationSettings.AsNoTracking()
            .SingleOrDefaultAsync(
                setting => setting.IntegrationKey == MatterBridgeWellKnownIds.SettingsKey && setting.SettingKey == MatterBridgeOptions.ConfigSettingKey,
                cancellationToken).ConfigureAwait(false);
        return optionsRow is null ? null : JsonSerializer.Deserialize<MatterBridgeOptions>(optionsRow.ValueJson, SerializerOptions);
    }

    private static async Task<IReadOnlyList<MatterDeviceRow>> ReadDevicesAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var blobs = await db.DeviceCloudExposures.AsNoTracking().OrderBy(exposure => exposure.LogicalDeviceId)
            .Select(exposure => new { exposure.LogicalDeviceId, exposure.MetadataJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var devices = new List<MatterDeviceRow>();
        foreach (var blob in blobs)
        {
            using var document = blob.MetadataJson;
            if (ExposureOf(document) is { } exposure) devices.Add(new MatterDeviceRow(blob.LogicalDeviceId, exposure));
        }

        return devices;
    }

    private static async Task<IReadOnlyList<MatterSceneRow>> ReadScenesAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        await db.Scenes.AsNoTracking().OrderBy(scene => scene.Id)
            .Join(
                db.SceneBridgeExposures.AsNoTracking().Where(exposure => exposure.IsExposed),
                scene => scene.Id, exposure => exposure.SceneId,
                (scene, _) => new MatterSceneRow(scene.Id, scene.Name, scene.IsEnabled))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    private static async Task<IReadOnlyList<MatterAreaLabelRow>> ReadAreaLabelsAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        await db.DeviceAreaLabels.AsNoTracking()
            .OrderBy(label => label.LogicalDeviceId).ThenBy(label => label.AreaId)
            .Select(label => new MatterAreaLabelRow(label.LogicalDeviceId, label.AreaId, label.Label))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    internal static MatterDeviceExposure? ExposureOf(JsonDocument? document)
    {
        if (document is not { RootElement.ValueKind: JsonValueKind.Object }) return null;
        var root = document.RootElement;
        if (!root.TryGetProperty("isExposed", out var exposed) || exposed.ValueKind != JsonValueKind.True) return null;
        return new MatterDeviceExposure(ExportedNameOf(root), OnOffKindOf(root, MatterBridgeWellKnownIds.OnOffKindKey), OnOffKindOf(root, MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey));
    }

    private static string? ExportedNameOf(JsonElement root) =>
        root.TryGetProperty(MatterBridgeWellKnownIds.ExportedNameKey, out var name)
        && name.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(name.GetString())
            ? name.GetString()
            : null;

    private static string? OnOffKindOf(JsonElement root, string key) =>
        root.TryGetProperty(key, out var kind) && kind.ValueKind == JsonValueKind.String
            ? MatterBridgeProjection.NormalizeOnOffKind(kind.GetString())
            : null;
}
