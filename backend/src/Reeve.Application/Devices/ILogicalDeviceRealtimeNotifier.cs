using Reeve.Contracts.Devices;

namespace Reeve.Application.Devices;

public interface ILogicalDeviceRealtimeNotifier
{
    Task NotifyLogicalDeviceChangedAsync(LogicalDeviceChangedEvent payload, CancellationToken ct = default);

    Task NotifyLogicalDeviceRemovedAsync(LogicalDeviceRemovedEvent payload, DeviceViewers? viewers, CancellationToken ct = default);

    Task NotifyActiveSourceChangedAsync(LogicalDeviceActiveSourceChangedEvent payload, CancellationToken ct = default);

    Task NotifyPhysicalDeviceRemovedAsync(PhysicalDeviceRemovedEvent payload, DeviceViewers? viewers, CancellationToken ct = default);
}
