namespace Reeve.Application.Devices.ModelFindings;

public interface IDeviceModelFindingVisibility
{
    Task<bool> CanSeeObjectAsync(Guid userId, string objectType, Guid objectId, CancellationToken cancellationToken);
    Task<IReadOnlySet<Guid>> FilterVisibleDevicesAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);
}
