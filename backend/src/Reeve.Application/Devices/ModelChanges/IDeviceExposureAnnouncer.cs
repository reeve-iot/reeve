namespace Reeve.Application.Devices.ModelChanges;

public sealed record DeviceExposureAnnouncement(Guid DeviceId, string DeviceName, ExposureAnnotation Annotation, bool EndpointNumbersLost,
    bool NotifyBridge = true)
{
    public static DeviceExposureAnnouncement BridgeOnly(Guid deviceId) => new(deviceId, "", ExposureAnnotation.Empty, false);
}

public interface IDeviceExposureAnnouncer
{
    Task AnnounceAsync(DeviceExposureAnnouncement announcement, CancellationToken cancellationToken);
}
