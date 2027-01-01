using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Authorization;

namespace Reeve.Api.Hubs;

public static class AdminHubGroups
{
    public static string Permission(string code) => $"perm:{code}";

    public const string IntegrationViewers = "integration_viewers";

    public const string HelperReaders = HelperHubGroups.Readers;

    public static string HelperReader(Guid userId) => HelperHubGroups.Reader(userId);

    public static string User(Guid userId) => $"alerts_user:{userId}";

    public static string SceneUser(Guid userId) => $"alerts_user_scenes:{userId}";

    public static string UserFor(AlertSubjectType subject, Guid userId) => subject == AlertSubjectType.Scene ? SceneUser(userId) : User(userId);
}

[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class AdminUpdatesHub : Hub
{
    public const string Route = "/hubs/admin";

    public const string WorkloadStatusChangedMethod = "WorkloadStatusChanged";

    public const string AlertsChangedMethod = "AlertsChanged";

    public const string HelperValueChangedMethod = "HelperValueChanged";

    private readonly AdminConnectionRegistry registry;
    private readonly IHubContext<AdminUpdatesHub> hubContext;

    public AdminUpdatesHub(AdminConnectionRegistry registry, IHubContext<AdminUpdatesHub> hubContext)
    {
        this.registry = registry;
        this.hubContext = hubContext;
    }

    public override async Task OnConnectedAsync()
    {
        var user = Context.User;
        if (user is not null && Guid.TryParse(user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var userId))
        {
            var held = AdminConnectionRegistry.RealtimePermissionCodes
                .Where(code => user.HasClaim(AuthenticationConstants.PermissionsClaim, code))
                .ToHashSet(StringComparer.Ordinal);
            if (held.Count > 0)
            {
                var connectionId = Context.ConnectionId;
                var scope = ScopeOf(user, held);
                foreach (var group in AdminConnectionRegistry.GroupsFor(userId, held, scope)) await Groups.AddToGroupAsync(connectionId, group);
                registry.Add(userId, connectionId, held, group => hubContext.Groups.AddToGroupAsync(connectionId, group),
                    group => hubContext.Groups.RemoveFromGroupAsync(connectionId, group), scope);
            }
        }

        await base.OnConnectedAsync();
    }

    private static AdminConnectionScope ScopeOf(System.Security.Claims.ClaimsPrincipal user, IReadOnlySet<string> held)
    {
        if (!Guid.TryParse(user.FindFirst(PatScopeClaims.TokenIdClaim)?.Value, out _)) return AdminConnectionScope.Session;
        return new AdminConnectionScope(held, Reeve.Infrastructure.Authentication.TokenPrincipalScope.AllowsAllDevices(user),
            Reeve.Infrastructure.Authentication.TokenPrincipalScope.StandsInForOwner(user));
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        registry.Remove(Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }
}
