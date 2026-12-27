using Reeve.Contracts;

namespace Reeve.Application.Devices;

public interface IDeviceEventLogQueryService
{
    Task<IReadOnlyCollection<DeviceEventLogResponse>> GetRecentEventsAsync(
        Guid userId,
        Guid? deviceId = null,
        int limit = 100,
        bool excludeRotations = false,
        CancellationToken cancellationToken = default);
}
