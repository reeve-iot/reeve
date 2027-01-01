using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;

namespace Reeve.Api.Realtime;

public sealed class SignalRLogicalDeviceRealtimeNotifier(
    IHubContext<DeviceUpdatesHub> hubContext,
    IDeviceViewerSnapshotProvider snapshotProvider) : ILogicalDeviceRealtimeNotifier
{
    public Task NotifyLogicalDeviceChangedAsync(LogicalDeviceChangedEvent payload, CancellationToken ct = default) =>
        SendAsync(snapshotProvider.TryGetViewers(payload.LogicalDeviceId), DeviceUpdatesHub.LogicalDeviceChangedMethod, payload, ct);

    public Task NotifyLogicalDeviceRemovedAsync(LogicalDeviceRemovedEvent payload, DeviceViewers? viewers, CancellationToken ct = default) =>
        SendAsync(viewers, DeviceUpdatesHub.LogicalDeviceRemovedMethod, payload, ct);

    public Task NotifyActiveSourceChangedAsync(LogicalDeviceActiveSourceChangedEvent payload, CancellationToken ct = default) =>
        SendAsync(snapshotProvider.TryGetViewers(payload.LogicalDeviceId), DeviceUpdatesHub.LogicalDeviceActiveSourceChangedMethod, payload, ct);

    public Task NotifyPhysicalDeviceRemovedAsync(PhysicalDeviceRemovedEvent payload, DeviceViewers? viewers, CancellationToken ct = default) =>
        SendAsync(viewers, DeviceUpdatesHub.PhysicalDeviceRemovedMethod, payload, ct);

    private Task SendAsync<TPayload>(DeviceViewers? viewers, string methodName, TPayload payload, CancellationToken ct) =>
        viewers is { GroupNames.Count: > 0 }
            ? hubContext.Clients.Groups(viewers.GroupNames).SendAsync(methodName, payload, ct)
            : Task.CompletedTask;
}
