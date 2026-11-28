using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelFindings;

public interface IDeviceModelFindingQuery
{
    Task<IReadOnlyList<DeviceModelFinding>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken);
    Task<IReadOnlyList<DeviceModelFinding>> ReadForObjectAsync(string objectType, Guid objectId, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<DeviceModelFindingObject, string>> ReadObjectNamesAsync(IReadOnlyCollection<DeviceModelFindingObject> objects, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, int>> CountOpenErrorsByObjectAsync(string objectType, IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, int>> CountOpenWarningsByObjectAsync(string objectType, IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken);
}
