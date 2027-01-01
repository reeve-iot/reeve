using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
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

    public static async Task ApplyAsync(ReeveDbContext db, DeviceIngestViewCache views, RehomeCarryPlan plan, Guid fromId, Guid toId, Guid owningPluginInstanceId,
        DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        if (plan.CopyExposure)
            await db.WritingAsync(
                ChangeSet.Of(ConfigGroup.Matter).With(new Change(ChangeKind.MatterExposure, toId)), () => db.Database.ExecuteSqlRawAsync(
                CopySql, [fromId, toId, owningPluginInstanceId, now.UtcDateTime, ExposedKey, NameKey], cancellationToken))
                .ConfigureAwait(false);

        if (!plan.ReleaseOwner) return;
        await StripAsync(db, fromId, now, cancellationToken).ConfigureAwait(false);
        await DeleteEmptyAsync(db, fromId, cancellationToken).ConfigureAwait(false);
        await MoveHelpersAsync(db, fromId, toId, now, logger, cancellationToken).ConfigureAwait(false);
        await DeviceCapabilityRows.MoveAsync(db, views, fromId, toId, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> StripAsync(ReeveDbContext db, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string[] carriedKeys = [ExposedKey, NameKey];
        return await db.DeviceCloudExposures.Where(row => row.LogicalDeviceId == deviceId && EF.Functions.JsonExistAny(row.MetadataJson!, carriedKeys))
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.MetadataJson, row => PostgresJsonFunctions.JsonbDelete(PostgresJsonFunctions.JsonbDelete(row.MetadataJson, ExposedKey), NameKey))
                .SetProperty(row => row.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> DeleteEmptyAsync(ReeveDbContext db, Guid deviceId, CancellationToken cancellationToken)
    {
        using var emptyObject = JsonDocument.Parse("{}");
        return await db.DeviceCloudExposures.Where(row => row.LogicalDeviceId == deviceId && row.MetadataJson == emptyObject)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MoveHelpersAsync(ReeveDbContext db, Guid fromId, Guid toId, DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        var stay = await DeviceReferenceMoves.MoveHelpersAsync(db, fromId, toId, now, cancellationToken).ConfigureAwait(false);
        foreach (var helper in stay)
            logger.LogWarning("Helper '{Name}' ({HelperId}) stays on retired device {DeviceId}: the device the source returned to already has a helper of that name.",
                helper.Name, helper.Id, fromId);
    }
}
