using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Hubs;

[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class DeviceUpdatesHub : Hub
{
    public const string Route = "/hubs/devices";
    public const string DeviceStateChangedMethod = "deviceStateChanged";
    public const string DeviceAvailabilityChangedMethod = "deviceAvailabilityChanged";
    public const string DeviceModelFindingsChangedMethod = "deviceModelFindingsChanged";
    public const string DeviceCommandStatusChangedMethod = "deviceCommandStatusChanged";
    public const string LogicalDeviceChangedMethod = "logicalDeviceChanged";
    public const string LogicalDeviceRemovedMethod = "logicalDeviceRemoved";
    public const string LogicalDeviceActiveSourceChangedMethod = "logicalDeviceActiveSourceChanged";
    public const string DeviceEventOccurredMethod = "deviceEventOccurred";
    public const string PhysicalDeviceRemovedMethod = "physicalDeviceRemoved";

    private readonly IUserConnectionRegistry userConnections;
    private readonly ILogger<DeviceUpdatesHub> logger;

    public DeviceUpdatesHub(IUserConnectionRegistry userConnections, ILogger<DeviceUpdatesHub> logger)
    {
        this.userConnections = userConnections;
        this.logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        if (Context.User is { } user && !TokenPrincipalScope.StandsInForOwner(user))
        {
            logger.LogWarning("Refused device hub connection {ConnectionId}: the token does not stand in for its owner.", Context.ConnectionId);
            Context.Abort();
            return;
        }

        if (TryGetUserId(out var userId))
        {
            userConnections.Add(userId, Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, Reeve.Application.Devices.DeviceViewers.GroupName(userId));
            if (!TokenPrincipalScope.IsToken(Context.User))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, Reeve.Api.Realtime.BabyMonitorHubGroups.ForUser(userId));
            }
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (TryGetUserId(out var userId))
        {
            userConnections.Remove(userId, Context.ConnectionId);
        }
        await base.OnDisconnectedAsync(exception);
    }

    public async Task SetDeviceStream(bool enabled)
    {
        if (!TryGetUserId(out var userId))
        {
            return;
        }

        var group = Reeve.Application.Devices.DeviceViewers.GroupName(userId);
        if (enabled)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, group);
        }
        else
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
        }
    }

    private bool TryGetUserId(out Guid userId)
    {
        return Guid.TryParse(Context.UserIdentifier, out userId);
    }
}
