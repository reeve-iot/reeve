using Reeve.Application.Devices;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Devices;

public sealed class NoOpDeviceRealtimeNotifier : IDeviceRealtimeNotifier
{
    public Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyDeviceSourceStateChangedAsync(DeviceSourceStateChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task NotifyDeviceDefinitionChangedAsync(DeviceDefinitionChangedEvent payload, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, Guid? requestedByUserId, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task NotifyDeviceEventOccurredAsync(DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}
