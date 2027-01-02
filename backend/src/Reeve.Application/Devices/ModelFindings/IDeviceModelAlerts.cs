using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Application.Devices.ModelFindings;

public interface IDeviceModelAlerts
{
    Task DeviceRehomedAsync(DeviceRehomeAnnouncement rehome, CancellationToken cancellationToken);

    Task DeviceExposureChangedAsync(DeviceExposureAnnouncement exposure, CancellationToken cancellationToken);
}
