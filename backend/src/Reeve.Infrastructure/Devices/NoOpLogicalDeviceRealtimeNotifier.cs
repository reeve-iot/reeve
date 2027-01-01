using Reeve.Application.Devices;
using Reeve.Contracts.Devices;

namespace Reeve.Infrastructure.Devices;

public sealed class NoOpLogicalDeviceRealtimeNotifier : ILogicalDeviceRealtimeNotifier
{
    public Task NotifyLogicalDeviceChangedAsync(LogicalDeviceChangedEvent payload, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyLogicalDeviceRemovedAsync(LogicalDeviceRemovedEvent payload, DeviceViewers? viewers, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyActiveSourceChangedAsync(LogicalDeviceActiveSourceChangedEvent payload, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyPhysicalDeviceRemovedAsync(PhysicalDeviceRemovedEvent payload, DeviceViewers? viewers, CancellationToken ct = default) => Task.CompletedTask;
}
