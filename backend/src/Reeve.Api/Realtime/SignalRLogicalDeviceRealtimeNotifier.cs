using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;

namespace Reeve.Api.Realtime;

public sealed class SignalRLogicalDeviceRealtimeNotifier(
    IHubContext<DeviceUpdatesHub> hubContext,
    IDeviceViewerSnapshotProvider snapshotProvider) : ILogicalDeviceRealtimeNotifier
{
    public async Task NotifyLogicalDeviceChangedAsync(LogicalDeviceChangedEvent payload, CancellationToken ct = default)
    {
        await NotifyAuthorizedUsersAsync(payload.LogicalDeviceId, DeviceUpdatesHub.LogicalDeviceChangedMethod, payload, ct);
    }

    public async Task NotifyLogicalDeviceRemovedAsync(LogicalDeviceRemovedEvent payload, CancellationToken ct = default)
    {
        await NotifyAuthorizedUsersAsync(payload.LogicalDeviceId, DeviceUpdatesHub.LogicalDeviceRemovedMethod, payload, ct);
    }

    public async Task NotifyActiveSourceChangedAsync(LogicalDeviceActiveSourceChangedEvent payload, CancellationToken ct = default)
    {
        await NotifyAuthorizedUsersAsync(payload.LogicalDeviceId, DeviceUpdatesHub.LogicalDeviceActiveSourceChangedMethod, payload, ct);
    }

    public async Task NotifyPhysicalDeviceRemovedAsync(PhysicalDeviceRemovedEvent payload, CancellationToken ct = default)
    {
        await NotifyAuthorizedUsersAsync(payload.LogicalDeviceId, DeviceUpdatesHub.PhysicalDeviceRemovedMethod, payload, ct);
    }

    private async Task NotifyAuthorizedUsersAsync<TPayload>(Guid logicalDeviceId, string methodName, TPayload payload, CancellationToken ct)
    {
        if (snapshotProvider.TryGetViewers(logicalDeviceId) is not { GroupNames.Count: > 0 } viewers)
        {
            return;
        }

        await hubContext.Clients.Groups(viewers.GroupNames).SendAsync(methodName, payload, ct);
    }
}
