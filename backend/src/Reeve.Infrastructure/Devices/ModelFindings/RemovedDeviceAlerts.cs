using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class RemovedDeviceAlerts(BrokenDependencyAlerts dependencies) : IFollow<DeviceRemoved>
{
    public Task HandleAsync(DeviceRemoved happened, IEventContext context, CancellationToken ct) =>
        dependencies.SettleNamingAsync(happened.DeviceIds, ct);
}
