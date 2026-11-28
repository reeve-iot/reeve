namespace Reeve.Application.Devices.ModelChanges;

public sealed record DeviceRehomeAnnouncement(Guid OldDeviceId, string OldDeviceName, Guid TargetDeviceId, string TargetDeviceName, bool OldRetired,
    ExposureAnnotation? Exposure = null);

public interface IDeviceRehomeAnnouncer
{
    Task AnnounceAsync(DeviceRehomeAnnouncement announcement, CancellationToken cancellationToken);
}
