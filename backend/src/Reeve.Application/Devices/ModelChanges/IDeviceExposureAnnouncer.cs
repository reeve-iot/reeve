namespace Reeve.Application.Devices.ModelChanges;

public sealed record DeviceExposureAnnouncement(Guid DeviceId, string DeviceName, ExposureAnnotation Annotation, bool EndpointNumbersLost);

public interface IDeviceExposureAnnouncer
{
    Task AnnounceAsync(DeviceExposureAnnouncement announcement, CancellationToken cancellationToken);
}
