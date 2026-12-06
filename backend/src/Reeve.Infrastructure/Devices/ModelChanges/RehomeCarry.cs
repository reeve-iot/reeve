using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal readonly record struct RehomeCarryPlan(bool CopyExposure, bool ReleaseOwner)
{
    public static RehomeCarryPlan For(bool targetCreated, bool ownerRetired) => new(targetCreated || ownerRetired, ownerRetired);
}

internal static class RehomeCarry
{
    private const string ExposedKey = DeviceExposureMetadataKeys.ExposedKey;
    private const string NameKey = MatterBridgeWellKnownIds.ExportedNameKey;

    private const string CopySql =
        "WITH src AS (SELECT t.metadata_json FROM integration.device_cloud_exposure AS t WHERE t.logical_device_id = {0} FOR UPDATE), "
        + "carried AS (SELECT jsonb_object_agg(e.key, e.value) AS doc FROM src AS t, jsonb_each(t.metadata_json) AS e WHERE e.key IN ({4}, {5})) "
        + "INSERT INTO integration.device_cloud_exposure AS d (logical_device_id, plugin_instance_id, metadata_json, updated_at_utc) "
        + "SELECT {1}, {2}, c.doc, {3} FROM carried AS c WHERE c.doc IS NOT NULL "
        + "ON CONFLICT (logical_device_id) DO UPDATE SET updated_at_utc = EXCLUDED.updated_at_utc, "
        + "metadata_json = ((COALESCE(d.metadata_json, jsonb_build_object()) - {4}::text) - {5}::text) || EXCLUDED.metadata_json";

    public static async Task ApplyAsync(ReeveDbContext db, RehomeCarryPlan plan, Guid fromId, Guid toId, Guid owningPluginInstanceId,
        DateTimeOffset now, ModelChangeEntries appends, ILogger logger, CancellationToken cancellationToken)
    {
        if (plan.CopyExposure)
        {
            var copied = await db.Database.ExecuteSqlRawAsync(CopySql, [fromId, toId, owningPluginInstanceId, now.UtcDateTime, ExposedKey, NameKey], cancellationToken)
                .ConfigureAwait(false);
            if (copied > 0) appends.Exposure(toId);
        }

        if (!plan.ReleaseOwner) return;
        await StripAsync(db, fromId, now, appends, cancellationToken).ConfigureAwait(false);
        await DeleteEmptyAsync(db, fromId, appends, cancellationToken).ConfigureAwait(false);
        await MoveHelpersAsync(db, fromId, toId, now, appends, logger, cancellationToken).ConfigureAwait(false);
        await DeviceCapabilityRows.MoveAsync(db, fromId, toId, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> StripAsync(ReeveDbContext db, Guid deviceId, DateTimeOffset now, ModelChangeEntries appends,
        CancellationToken cancellationToken)
    {
        string[] carriedKeys = [ExposedKey, NameKey];
        var stripped = await db.DeviceCloudExposures.Where(row => row.LogicalDeviceId == deviceId && EF.Functions.JsonExistAny(row.MetadataJson!, carriedKeys))
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.MetadataJson, row => PostgresJsonFunctions.JsonbDelete(PostgresJsonFunctions.JsonbDelete(row.MetadataJson, ExposedKey), NameKey))
                .SetProperty(row => row.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);
        if (stripped > 0) appends.Exposure(deviceId);
        return stripped;
    }

    internal static async Task<int> DeleteEmptyAsync(ReeveDbContext db, Guid deviceId, ModelChangeEntries appends, CancellationToken cancellationToken)
    {
        using var emptyObject = JsonDocument.Parse("{}");
        var emptied = await db.DeviceCloudExposures.Where(row => row.LogicalDeviceId == deviceId && row.MetadataJson == emptyObject)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        if (emptied > 0) appends.Exposure(deviceId);
        return emptied;
    }

    private static async Task MoveHelpersAsync(ReeveDbContext db, Guid fromId, Guid toId, DateTimeOffset now, ModelChangeEntries appends, ILogger logger, CancellationToken cancellationToken)
    {
        var stay = await DeviceReferenceMoves.MoveHelpersAsync(db, fromId, toId, now, appends, cancellationToken).ConfigureAwait(false);
        foreach (var helper in stay)
            logger.LogWarning("Helper '{Name}' ({HelperId}) stays on retired device {DeviceId}: the device the source returned to already has a helper of that name.",
                helper.Name, helper.Id, fromId);
    }
}
