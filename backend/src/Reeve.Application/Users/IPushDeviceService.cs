using Reeve.Contracts;

namespace Reeve.Application.Users;

public interface IPushDeviceService
{
    Task<PushDeviceResponse> RegisterDeviceAsync(Guid userId, RegisterPushDeviceRequest request, CancellationToken cancellationToken = default);
    Task<bool> UnregisterDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<PushDeviceResponse>> GetUserDevicesAsync(Guid userId, CancellationToken cancellationToken = default);
}
