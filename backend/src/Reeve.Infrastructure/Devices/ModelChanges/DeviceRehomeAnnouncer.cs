using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceRehomeAnnouncer(IDeviceModelAlerts alerts) : IDeviceRehomeAnnouncer
{
    public async Task AnnounceAsync(DeviceRehomeAnnouncement announcement, CancellationToken cancellationToken)
    {
        await alerts.DeviceRehomedAsync(announcement, cancellationToken).ConfigureAwait(false);
        if (announcement.Exposure is { WarrantsAlert: true } exposureChange)
            await alerts.DeviceExposureChangedAsync(new DeviceExposureAnnouncement(announcement.TargetDeviceId, announcement.TargetDeviceName,
                exposureChange, true, false), cancellationToken).ConfigureAwait(false);
    }
}
