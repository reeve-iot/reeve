using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.Reconciling;

internal static class DeviceStateLoader
{
    internal static Task<List<DeviceRow>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.LogicalDevices.AsNoTracking()
            .OrderBy(device => device.Id)
            .Select(device => new DeviceRow(
                device.Id,
                device.FriendlyName,
                device.DeviceType,
                device.RetiredAtUtc,
                device.Sources
                    .OrderBy(source => source.Id)
                    .Select(source => new SourceRow(source.Id, source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType))
                    .ToList(),
                device.FailoverPolicy,
                device.CriticalCapabilityKeysJson,
                device.FreshnessTtlSecondsOverride,
                device.Room == null ? null : device.Room.Name,
                device.RoomId,
                device.ExcludeFromAverageTemperature,
                device.BasicTilePreferences,
                device.ReplacedByDeviceId))
            .ToListAsync(cancellationToken);
}
