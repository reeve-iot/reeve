using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Fakes;

internal sealed class InMemoryDeviceExposureMetadataStore(ReeveDbContext db) : IDeviceExposureMetadataStore
{
    public async Task<JsonDocument> SetKeyAsync(Guid logicalDeviceId, Guid owningPluginInstanceId, string key, string? valueJson, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.DeviceCloudExposures.FirstOrDefaultAsync(m => m.LogicalDeviceId == logicalDeviceId, ct);
        var root = row?.MetadataJson is { RootElement.ValueKind: JsonValueKind.Object } existing
            ? JsonNode.Parse(existing.RootElement.GetRawText())!.AsObject()
            : new JsonObject();
        if (valueJson is null)
        {
            root.Remove(key);
        }
        else
        {
            root[key] = JsonNode.Parse(valueJson);
        }

        var merged = JsonDocument.Parse(root.ToJsonString());
        if (row is null)
        {
            db.DeviceCloudExposures.Add(new DeviceCloudExposure(logicalDeviceId, owningPluginInstanceId, merged, now));
        }
        else
        {
            row.Update(row.PluginInstanceId, merged, now);
        }
        await db.SaveChangesAsync(ct);
        return merged;
    }

    public Task ReplacePluginKeysAsync(Guid logicalDeviceId, Guid pluginInstanceId, string? pluginMetadataJson, DateTimeOffset now, CancellationToken ct) =>
        throw new NotSupportedException("Plugin writes are SQL; they are tested on Postgres.");

    public Task<bool> ClearPluginKeysAsync(Guid logicalDeviceId, DateTimeOffset now, CancellationToken ct) =>
        throw new NotSupportedException("Plugin writes are SQL; they are tested on Postgres.");
}
