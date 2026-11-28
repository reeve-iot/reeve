using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed record DeviceModelRedescribeSource(Guid PluginInstanceId, string ExternalId, Guid LogicalDeviceId);

public interface IDeviceModelRedescribeSourceResolver
{
    Task<DeviceModelRedescribeSource?> ResolveAsync(Guid sourceId, CancellationToken cancellationToken);
}

public sealed class DeviceModelRedescribeSourceResolver(ReeveDbContext db) : IDeviceModelRedescribeSourceResolver
{
    public async Task<DeviceModelRedescribeSource?> ResolveAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        var row = await db.DeviceSources.AsNoTracking().Where(source => source.Id == sourceId)
            .Select(source => new { source.PluginInstanceId, source.ExternalId, LogicalDeviceId = EF.Property<Guid?>(source, "LogicalDeviceId") })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row?.LogicalDeviceId is { } deviceId ? new DeviceModelRedescribeSource(row.PluginInstanceId, row.ExternalId, deviceId) : null;
    }
}
