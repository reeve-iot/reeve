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
    public const string DeviceSourceStateChangedMethod = "deviceSourceStateChanged";
    public const string DeviceDefinitionChangedMethod = "deviceDefinitionChanged";
    public const string DeviceAvailabilityChangedMethod = "deviceAvailabilityChanged";
    public const string DeviceModelFindingsChangedMethod = "deviceModelFindingsChanged";
    public const string DeviceCommandStatusChangedMethod = "deviceCommandStatusChanged";
    public const string LogicalDeviceChangedMethod = "logicalDeviceChanged";
    public const string LogicalDeviceRemovedMethod = "logicalDeviceRemoved";
    public const string LogicalDeviceActiveSourceChangedMethod = "logicalDeviceActiveSourceChanged";
    public const string DeviceEventOccurredMethod = "deviceEventOccurred";
    public const string PhysicalDeviceRemovedMethod = "physicalDeviceRemoved";
    public const string ChangedMethod = "changed";
    public const string ChangesMissedMethod = "changesMissed";

    private readonly DeviceConnectionRegistry registry;
    private readonly IHubContext<DeviceUpdatesHub> hubContext;

    public DeviceUpdatesHub(DeviceConnectionRegistry registry, IHubContext<DeviceUpdatesHub> hubContext)
    {
        this.registry = registry;
        this.hubContext = hubContext;
    }

    public override async Task OnConnectedAsync()
    {
        if (Context.User is { } user && TryGetUserId(out var userId))
        {
            var connectionId = Context.ConnectionId;
            var held = user.FindAll(AuthenticationConstants.PermissionsClaim)
                .Select(claim => claim.Value)
                .ToHashSet(StringComparer.Ordinal);
            await registry.AddAsync(
                connectionId, userId, held, ScopeOf(user, held),
                group => hubContext.Groups.AddToGroupAsync(connectionId, group),
                group => hubContext.Groups.RemoveFromGroupAsync(connectionId, group));
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        registry.Remove(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    public Task SetDeviceStream(bool enabled) => registry.SetMutedAsync(Context.ConnectionId, !enabled);

    private static DeviceConnectionScope ScopeOf(System.Security.Claims.ClaimsPrincipal user, IReadOnlySet<string> held) =>
        TokenPrincipalScope.IsToken(user)
            ? new DeviceConnectionScope(held, TokenPrincipalScope.StandsInForOwner(user), true)
            : DeviceConnectionScope.Session;

    private bool TryGetUserId(out Guid userId)
    {
        return Guid.TryParse(Context.UserIdentifier, out userId);
    }
}
