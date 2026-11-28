using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceExposureAnnouncer(IDeviceModelAlerts alerts) : IDeviceExposureAnnouncer
{
    public async Task AnnounceAsync(DeviceExposureAnnouncement announcement, CancellationToken cancellationToken)
    {
        if (announcement.Annotation.WarrantsAlert)
            await alerts.DeviceExposureChangedAsync(announcement, cancellationToken).ConfigureAwait(false);
    }
}
