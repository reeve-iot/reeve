using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.Reconciling;

internal static class DeviceStateLoader
{
    internal static Task<List<DeviceRow>> LoadAsync(ReeveDbContext db, IReadOnlySet<Guid>? ids, CancellationToken cancellationToken)
    {
        var devices = db.LogicalDevices.AsNoTracking();
        if (ids is not null)
        {
            var list = ids.ToArray();
            devices = devices.Where(device => list.Contains(device.Id));
        }

        return devices
            .Select(device => new DeviceRow(
                device.Id,
                device.FriendlyName,
                device.DeviceType,
                device.RetiredAtUtc,
                device.Sources.Select(source => new SourceRow(source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType)).ToList()))
            .ToListAsync(cancellationToken);
    }
}
