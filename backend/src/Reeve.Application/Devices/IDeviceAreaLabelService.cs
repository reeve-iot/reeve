using Reeve.Contracts;

namespace Reeve.Application.Devices;

public interface IDeviceAreaLabelService
{
    Task<DeviceAreaLabelsResponse> GetAsync(Guid actorUserId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<DeviceAreaLabelsResponse> SetAsync(Guid actorUserId, Guid deviceId, SetDeviceAreaLabelRequest request, CancellationToken cancellationToken = default);
}
