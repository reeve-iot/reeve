namespace Reeve.Application.Devices;

public interface IDeviceViewerSnapshotProvider
{
    DeviceViewers? TryGetViewers(Guid logicalDeviceId);
}
