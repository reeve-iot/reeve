using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Telemetry;
using Reeve.Contracts;

namespace Reeve.Api.Realtime;

public sealed class SignalRDeviceRealtimeNotifier(
    IHubContext<DeviceUpdatesHub> hubContext,
    IDeviceViewerSnapshotProvider snapshotProvider,
    DomainMetrics domainMetrics) : IDeviceRealtimeNotifier
{
    public Task NotifyDeviceModelFindingsChangedAsync(DeviceModelFindingsChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public async Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default)
    {
        await NotifyAuthorizedUsersAsync(payload.DeviceId, DeviceUpdatesHub.DeviceStateChangedMethod, payload, cancellationToken);
    }

    public async Task NotifyDeviceSourceStateChangedAsync(DeviceSourceStateChangedEvent payload, CancellationToken cancellationToken = default)
    {
        await NotifyAuthorizedUsersAsync(payload.DeviceId, DeviceUpdatesHub.DeviceSourceStateChangedMethod, payload, cancellationToken);
    }

    public async Task NotifyDeviceDefinitionChangedAsync(DeviceDefinitionChangedEvent payload, CancellationToken cancellationToken = default)
    {
        await NotifyAuthorizedUsersAsync(payload.DeviceId, DeviceUpdatesHub.DeviceDefinitionChangedMethod, payload, cancellationToken);
    }

    public async Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default)
    {
        await NotifyAuthorizedUsersAsync(payload.DeviceId, DeviceUpdatesHub.DeviceAvailabilityChangedMethod, payload, cancellationToken);
    }

    public async Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, Guid? requestedByUserId, CancellationToken cancellationToken = default)
    {
        if (snapshotProvider.TryGetViewers(payload.DeviceId) is not { GroupNames.Count: > 0 } viewers)
            return;

        foreach (var shown in viewers.UserIds.GroupBy(viewer => snapshotProvider.SenderNameShownTo(viewer, requestedByUserId)))
        {
            await hubContext.Clients.Groups(shown.Select(DeviceViewers.GroupName).ToArray()).SendAsync(
                DeviceUpdatesHub.DeviceCommandStatusChangedMethod, payload with { RequestedBy = shown.Key }, cancellationToken);
        }

        domainMetrics.RecordSignalRMessagesSent(viewers.UserIds.Count, filtered: false);
    }

    public async Task NotifyDeviceEventOccurredAsync(DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default)
    {
        await NotifyAuthorizedUsersAsync(payload.DeviceId, DeviceUpdatesHub.DeviceEventOccurredMethod, payload, cancellationToken);
    }

    private async Task NotifyAuthorizedUsersAsync<TPayload>(Guid deviceId, string methodName, TPayload payload, CancellationToken cancellationToken)
    {
        if (snapshotProvider.TryGetViewers(deviceId) is not { GroupNames.Count: > 0 } viewers)
            return;

        await hubContext.Clients.Groups(viewers.GroupNames).SendAsync(methodName, payload, cancellationToken);
        domainMetrics.RecordSignalRMessagesSent(viewers.UserIds.Count, filtered: false);
    }
}
