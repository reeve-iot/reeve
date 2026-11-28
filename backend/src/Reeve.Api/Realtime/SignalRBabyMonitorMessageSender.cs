using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;

namespace Reeve.Api.Realtime;

public sealed class SignalRBabyMonitorMessageSender(IHubContext<DeviceUpdatesHub> hub) : IBabyMonitorMessageSender
{
    public Task SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken)
        => hub.Clients.Group(BabyMonitorHubGroups.ForUser(userId)).SendAsync(BabyMonitorMessage.HubMethod, message, cancellationToken);
}
