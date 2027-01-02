using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelChanges;

public interface ICollapseStuckAlerts
{
    Task StoreAsync(DeviceModelJob job, string? lastError, Func<Task> write, CancellationToken cancellationToken);

    Task<int> ReconcileAsync(CancellationToken cancellationToken);
}
