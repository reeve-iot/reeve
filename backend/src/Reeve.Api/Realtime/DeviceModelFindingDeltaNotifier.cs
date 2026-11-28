using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Api.Realtime;

public sealed class DeviceModelFindingDeltaNotifier(
    IHubContext<DeviceUpdatesHub> hubContext,
    IDeviceViewerSnapshotProvider snapshotProvider,
    IDeviceModelFindingVisibility findingVisibility,
    DomainMetrics domainMetrics) : IDeviceModelFindingDeltaNotifier
{
    public async Task NotifyDeviceModelFindingsChangedAsync(DeviceModelFindingsChangedEvent payload, CancellationToken cancellationToken)
    {
        if (snapshotProvider.TryGetViewers(payload.DeviceId) is not { UserIds.Count: > 0 } viewers) return;
        var sent = 0;
        foreach (var userId in viewers.UserIds)
        {
            var visible = new List<DeviceModelFindingObject>();
            foreach (var item in payload.Objects.Distinct())
                if (await findingVisibility.CanSeeObjectAsync(userId, item.ObjectType, item.ObjectId, cancellationToken)) visible.Add(item);
            await hubContext.Clients.Group(DeviceViewers.GroupName(userId)).SendAsync(
                DeviceUpdatesHub.DeviceModelFindingsChangedMethod, payload with { Objects = visible }, cancellationToken);
            sent++;
        }
        domainMetrics.RecordSignalRMessagesSent(sent, sent != viewers.UserIds.Count);
    }
}
