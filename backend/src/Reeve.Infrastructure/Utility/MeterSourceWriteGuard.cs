using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Utility;

internal interface IMeterSourceWriteGuard
{
    Task WriteAsync(Guid sourceDeviceId, Func<Task> write, CancellationToken cancellationToken);
}

internal sealed class PluginDeletionMeterSourceGuard(ReeveDbContext dbContext, Lazy<IClusterSlots> slots) : IMeterSourceWriteGuard
{
    public async Task WriteAsync(Guid sourceDeviceId, Func<Task> write, CancellationToken cancellationToken)
    {
        await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext, async () =>
        {
            await RefuseWhileEveryFeedingInstanceIsDeletedAsync(sourceDeviceId, cancellationToken);
            await write();
        }, cancellationToken);
    }

    private async Task RefuseWhileEveryFeedingInstanceIsDeletedAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var feeding = await dbContext.DeviceSources.AsNoTracking()
            .Where(source => source.LogicalDeviceId == deviceId)
            .Select(source => source.PluginInstanceId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (feeding.Count == 0) return;

        var ids = feeding.Order().ToArray();
        var instances = await dbContext.PluginInstances
            .FromSql($"SELECT * FROM integration.plugin_instances WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR SHARE")
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var beingDeleted = new List<string>();
        foreach (var instance in instances)
        {
            if (instance.IsDeleting)
            {
                beingDeleted.Add(instance.DisplayName);
                continue;
            }
            if (instance.DeletionHolder is not { } holder) return;
            var holders = await slots.Value.ReadHoldersAsync(PluginRepositoryService.UpdateStartLockKey(instance.PluginTypeId), cancellationToken);
            if (!holders.Any(live => live.Id == holder)) return;
            beingDeleted.Add(instance.DisplayName);
        }

        if (instances.Count == feeding.Count)
            throw new UtilityMeterSourceBeingDeletedException(deviceId, beingDeleted);
    }
}
