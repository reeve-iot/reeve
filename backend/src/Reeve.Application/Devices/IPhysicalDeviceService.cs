using Reeve.Contracts;

namespace Reeve.Application.Devices;

public interface IPhysicalDeviceService
{
    Task<IReadOnlyCollection<PhysicalDeviceSummaryResponse>> GetPhysicalDevicesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<PhysicalDeviceDetailResponse> GetPhysicalDeviceAsync(Guid userId, Guid deviceSourceId, CancellationToken cancellationToken = default);
}
