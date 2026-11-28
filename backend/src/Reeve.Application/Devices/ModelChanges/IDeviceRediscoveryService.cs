using Reeve.Contracts.Devices;

namespace Reeve.Application.Devices.ModelChanges;

public interface IDeviceRediscoveryService
{
    Task<RediscoveryJobResponse> StartAsync(Guid sourceId, RediscoverRequest request, CancellationToken cancellationToken);

    Task<RediscoveryJobResponse?> GetAsync(Guid sourceId, Guid jobId, CancellationToken cancellationToken);
}
