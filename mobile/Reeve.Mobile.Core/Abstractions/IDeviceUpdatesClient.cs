using Reeve.Contracts;
using Reeve.Contracts.Automations;

namespace Reeve.Mobile.Core.Abstractions;

public interface IDeviceUpdatesClient : IAsyncDisposable
{
    event Action<DeviceStateChangedEvent>? DeviceStateChanged;

    event Action<DeviceDefinitionChangedEvent>? DeviceDefinitionChanged;

    event Action<DeviceAvailabilityChangedEvent>? DeviceAvailabilityChanged;

    event Action<DeviceCommandStatusChangedEvent>? DeviceCommandStatusChanged;

    event Action<AutomationNotificationEvent>? AutomationNotificationReceived;

    event Action<BabyMonitorMessage>? BabyMonitorMessageReceived;

    bool IsConnected { get; }

    bool IsInterrupted { get; }

    object? UnbrokenStream { get; }

    event Action? InterruptedChanged;

    event Action? Resynchronised;

    event Action? ListRefreshDue;

    Task SetAppVisibleAsync(bool visible);

    IDisposable HoldDeviceStream();

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}
