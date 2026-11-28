using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelChanges;

public interface ICollapseStuckAlerts
{
    Task RaiseAsync(DeviceModelJob job, string lastError, CancellationToken cancellationToken);

    Task ClearAsync(DeviceModelJob job, CancellationToken cancellationToken);

    Task<int> ReconcileAsync(CancellationToken cancellationToken);
}
