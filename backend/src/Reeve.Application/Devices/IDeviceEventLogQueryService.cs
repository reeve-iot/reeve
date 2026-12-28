using Reeve.Contracts;

namespace Reeve.Application.Devices;

public enum RotationFilter
{
    Exclude,
    LatestPerButton,
}

public interface IDeviceEventLogQueryService
{
    Task<IReadOnlyCollection<DeviceEventLogResponse>> GetRecentEventsAsync(
        Guid userId,
        Guid? deviceId = null,
        int limit = 100,
        RotationFilter? rotations = null,
        CancellationToken cancellationToken = default);
}
