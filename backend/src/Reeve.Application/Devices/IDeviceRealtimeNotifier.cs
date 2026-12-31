using Reeve.Contracts;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Application.Devices;

public interface IDeviceRealtimeNotifier
{
    Task NotifyDeviceModelFindingsChangedAsync(DeviceModelFindingsChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default);

    Task NotifyDeviceSourceStateChangedAsync(DeviceSourceStateChangedEvent payload, CancellationToken cancellationToken = default);

    Task NotifyDeviceDefinitionChangedAsync(DeviceDefinitionChangedEvent payload, CancellationToken cancellationToken = default);

    Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default);

    Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, Guid? requestedByUserId, CancellationToken cancellationToken = default);

    Task NotifyDeviceEventOccurredAsync(DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default);
}
