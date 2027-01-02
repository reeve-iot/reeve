using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal interface IMeterSourceWriteGuard
{
    Task WriteAsync(Guid sourceDeviceId, Func<Task> write, CancellationToken cancellationToken);
}

internal sealed class PluginDeletionMeterSourceGuard(ReeveDbContext dbContext) : IMeterSourceWriteGuard
{
    public async Task WriteAsync(Guid sourceDeviceId, Func<Task> write, CancellationToken cancellationToken)
    {
        await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext, async () =>
        {
            await DeviceModelLock.TakeAsync(dbContext, cancellationToken);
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

        if (instances.All(instance => instance.IsDeleting))
            throw new UtilityMeterSourceBeingDeletedException(deviceId, [.. instances.Select(instance => instance.DisplayName)]);
    }
}
