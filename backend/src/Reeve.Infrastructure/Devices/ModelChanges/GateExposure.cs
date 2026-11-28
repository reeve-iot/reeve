using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class GateExposure
{
    public static async Task<bool> IsExposedAsync(ReeveDbContext db, Guid deviceId, CancellationToken cancellationToken) =>
        (await db.DeviceCloudExposures.AsNoTracking().Where(row => row.LogicalDeviceId == deviceId).Select(row => row.MetadataJson)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)) is { } metadata && MatterBridgeIntegrationService.ReadExposed(metadata);

    public static async Task<bool> IsActiveSourceAsync(ReeveDbContext db, Guid deviceId, Guid sourceId, int sourceCount,
        CancellationToken cancellationToken)
    {
        if (sourceCount <= 1) return true;
        var device = await db.LogicalDevices.AsNoTracking().Include(item => item.Sources).ThenInclude(source => source.CurrentState)
            .SingleOrDefaultAsync(item => item.Id == deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null) return false;
        var active = device.ActiveSourceId ?? device.Sources.Where(source => source.CurrentState?.CapabilityDescriptorJson is not null)
            .OrderByDescending(source => source.CurrentState!.LastSeenAtUtc).FirstOrDefault()?.Id;
        return active == sourceId;
    }
}
