using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;

internal static class MatterBridgeStateLoader
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<MatterBridgeRows> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var optionsRow = await db.IntegrationSettings.AsNoTracking()
            .SingleOrDefaultAsync(
                setting => setting.IntegrationKey == MatterBridgeWellKnownIds.SettingsKey && setting.SettingKey == "config",
                cancellationToken).ConfigureAwait(false);
        var options = optionsRow is null ? null : JsonSerializer.Deserialize<MatterBridgeOptions>(optionsRow.ValueJson, SerializerOptions);

        var blobs = await db.DeviceCloudExposures.AsNoTracking().OrderBy(exposure => exposure.LogicalDeviceId)
            .Select(exposure => new { exposure.LogicalDeviceId, exposure.MetadataJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var devices = new List<MatterDeviceRow>();
        foreach (var blob in blobs)
        {
            using var document = blob.MetadataJson;
            if (ExposureOf(document) is { } exposure) devices.Add(new MatterDeviceRow(blob.LogicalDeviceId, exposure));
        }

        var scenes = await db.Scenes.AsNoTracking().OrderBy(scene => scene.Id)
            .Join(
                db.SceneBridgeExposures.AsNoTracking().Where(exposure => exposure.IsExposed),
                scene => scene.Id, exposure => exposure.SceneId,
                (scene, _) => new MatterSceneRow(scene.Id, scene.Name, scene.IsEnabled))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var areaLabels = await db.DeviceAreaLabels.AsNoTracking()
            .OrderBy(label => label.LogicalDeviceId).ThenBy(label => label.AreaId)
            .Select(label => new MatterAreaLabelRow(label.LogicalDeviceId, label.AreaId, label.Label))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new MatterBridgeRows(options, devices, scenes) { AreaLabels = areaLabels };
    }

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
