namespace Reeve.Application.Devices.ModelFindings;

public sealed record DeviceModelFindingObject(string ObjectType, Guid ObjectId);

public sealed record DeviceModelFindingsChangedEvent(Guid DeviceId, IReadOnlyList<DeviceModelFindingObject> Objects);

public interface IDeviceModelFindingDeltaNotifier
{
    Task NotifyDeviceModelFindingsChangedAsync(DeviceModelFindingsChangedEvent payload, CancellationToken cancellationToken);
}
