using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Realtime;

public static class AdminRealtime
{
    public static Task NotifyRecoveryStatusChangedAsync(IHubContext<AdminUpdatesHub> hubContext, CancellationToken cancellationToken = default) =>
        hubContext.Clients.Group(AdminHubGroups.Permission(PermissionCodes.HomeManage))
            .SendAsync(AdminUpdatesHub.RecoveryStatusChangedMethod, cancellationToken);
}
