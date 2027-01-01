using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Hubs;

public sealed class AdminUpdatesHubTests
{
    [Fact]
    public async Task A_connection_joins_one_group_per_permission_it_holds_and_its_own_user_group_when_it_may_see_subject_alerts()
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, userId, PermissionCodes.HomeManage, PermissionCodes.DevicesManage);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo(
            [AdminHubGroups.Permission(PermissionCodes.HomeManage), AdminHubGroups.Permission(PermissionCodes.DevicesManage), AdminHubGroups.User(userId)]);
        registry.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_connection_holding_no_permission_of_a_subject_alert_kind_never_joins_a_user_group()
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(new AdminConnectionRegistry(), userId, PermissionCodes.HomeManage, PermissionCodes.EgressView);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().NotContain(AdminHubGroups.User(userId));
    }

    [Fact]
    public async Task A_token_connection_never_joins_a_group_its_token_does_not_grant_after_a_recheck()
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, userId, TokenClaims(), PermissionCodes.EgressView);
        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.EgressView, PermissionCodes.IntegrationsManage, PermissionCodes.HomeManage, PermissionCodes.DevicesManage }).WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.EgressView)]);
    }

    [Fact]
    public async Task A_token_connection_can_lose_a_permission_but_a_session_connection_can_gain_one()
    {
        var token = new AdminConnectionRegistry();
        var (tokenHub, tokenGroups) = Build(token, Guid.NewGuid(), TokenClaims(), PermissionCodes.EgressView, PermissionCodes.HomeManage);
        await tokenHub.OnConnectedAsync();
        var session = new AdminConnectionRegistry();
        var (sessionHub, sessionGroups) = Build(session, Guid.NewGuid(), [], PermissionCodes.EgressView);
        await sessionHub.OnConnectedAsync();
        IReadOnlySet<string> Roles(Guid _) => new HashSet<string> { PermissionCodes.EgressView, PermissionCodes.IntegrationsManage };

        await token.RecheckAsync(Roles);
        await session.RecheckAsync(Roles);

        Removed(tokenGroups).Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.HomeManage)]);
        JoinedGroups(sessionGroups).Should().Contain(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
    }

    [Fact]
    public async Task A_token_that_limits_devices_never_joins_the_user_group_but_one_that_does_not_limit_them_does()
    {
        var registry = new AdminConnectionRegistry();
        var limited = Guid.NewGuid();
        var (limitedHub, limitedGroups) = Build(registry, limited,
            TokenClaims(new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] })),
            PermissionCodes.DevicesManage, PermissionCodes.AutomationsManage);
        var open = Guid.NewGuid();
        var (openHub, openGroups) = Build(new AdminConnectionRegistry(), open, TokenClaims(PatScope.FullAccess), PermissionCodes.DevicesManage, PermissionCodes.AutomationsManage);

        await limitedHub.OnConnectedAsync();
        await openHub.OnConnectedAsync();
        await registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.DevicesManage, PermissionCodes.AutomationsManage }).WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(limitedGroups).Should().Contain(AdminHubGroups.Permission(PermissionCodes.DevicesManage)).And.NotContain(AdminHubGroups.User(limited));
        JoinedGroups(openGroups).Should().Contain(AdminHubGroups.User(open));
    }

    [Fact]
    public async Task A_token_without_a_scope_claim_limits_no_devices_and_joins_the_user_group()
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(new AdminConnectionRegistry(), userId, [new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString())],
            PermissionCodes.DevicesManage, PermissionCodes.AutomationsManage);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().Contain(AdminHubGroups.User(userId));
    }

    [Fact]
    public async Task A_token_holding_only_some_subject_permissions_never_joins_the_user_group_whatever_its_owner_holds()
    {
        var registry = new AdminConnectionRegistry();
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(registry, userId, TokenClaims(), PermissionCodes.DevicesManage);
        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.DevicesManage, PermissionCodes.AutomationsManage }).WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.DevicesManage)]);
    }

    [Fact]
    public async Task A_token_without_the_scene_permission_keeps_the_user_group_but_never_joins_the_scene_user_group()
    {
        var withoutScenes = Guid.NewGuid();
        var (hub, groups) = Build(new AdminConnectionRegistry(), withoutScenes, TokenClaims(), PermissionCodes.DevicesManage, PermissionCodes.AutomationsManage);
        var withScenes = Guid.NewGuid();
        var (scenesHub, scenesGroups) = Build(new AdminConnectionRegistry(), withScenes, TokenClaims(), PermissionCodes.ScenesManage);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await scenesHub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().Contain(AdminHubGroups.User(withoutScenes)).And.NotContain(AdminHubGroups.SceneUser(withoutScenes));
        JoinedGroups(scenesGroups).Should().Contain(AdminHubGroups.SceneUser(withScenes)).And.NotContain(AdminHubGroups.User(withScenes));
    }

    [Fact]
    public async Task A_connection_never_joins_the_group_of_a_permission_it_does_not_hold()
    {
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, Guid.NewGuid(), PermissionCodes.EgressView);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().Contain(AdminHubGroups.Permission(PermissionCodes.EgressView));
        JoinedGroups(groups).Should().NotContain(AdminHubGroups.Permission(PermissionCodes.HomeManage));
        JoinedGroups(groups).Should().NotContain(AdminHubGroups.Permission(PermissionCodes.IntegrationsManage));
    }

    [Fact]
    public async Task A_caller_without_any_permission_the_hub_pushes_for_joins_no_group_at_all()
    {
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, Guid.NewGuid(), PermissionCodes.DevicesView, PermissionCodes.RoomsView);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        groups.ReceivedCalls().Should().BeEmpty();
        registry.Count.Should().Be(0);
    }

    [Fact]
    public async Task Revocation_recheck_removes_the_connection_from_every_group_it_joined()
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, userId, PermissionCodes.HomeManage, PermissionCodes.IntegrationsManage);
        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await registry.RecheckAsync(_ => new HashSet<string>()).WaitAsync(TimeSpan.FromSeconds(5));

        var left = groups.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IGroupManager.RemoveFromGroupAsync))
            .Select(call => (string)call.GetArguments()[1]!).ToArray();
        left.Should().BeEquivalentTo(JoinedGroups(groups));
        registry.Count.Should().Be(0);
    }

    [Fact]
    public async Task Disconnect_removes_the_connection_from_the_registry()
    {
        var registry = new AdminConnectionRegistry();
        var (hub, _) = Build(registry, Guid.NewGuid(), PermissionCodes.HomeManage);
        await hub.OnConnectedAsync();
        await hub.OnDisconnectedAsync(null).WaitAsync(TimeSpan.FromSeconds(5));

        registry.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(PermissionCodes.HelpersManage)]
    [InlineData(PermissionCodes.DashboardsView)]
    public async Task A_connection_holding_a_helper_read_permission_joins_the_helper_groups(string permission)
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(new AdminConnectionRegistry(), userId, permission);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo(
            [AdminHubGroups.Permission(permission), AdminHubGroups.HelperReaders, AdminHubGroups.HelperReader(userId)]);
    }

    [Fact]
    public async Task A_connection_that_loses_the_helper_read_permission_leaves_the_helper_groups()
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, userId, PermissionCodes.HomeManage, PermissionCodes.DashboardsView);
        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.HomeManage }).WaitAsync(TimeSpan.FromSeconds(5));

        Removed(groups).Should().Contain([AdminHubGroups.HelperReaders, AdminHubGroups.HelperReader(userId)]);
    }

    [Fact]
    public async Task A_token_that_stands_in_for_its_owner_joins_both_helper_groups()
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(new AdminConnectionRegistry(), userId, TokenClaims(), PermissionCodes.DashboardsView);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo(
            [AdminHubGroups.Permission(PermissionCodes.DashboardsView), AdminHubGroups.HelperReaders, AdminHubGroups.HelperReader(userId)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_narrowed_token_that_may_read_helpers_never_joins_the_helper_group_of_its_owner(bool byDevices)
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, userId, TokenClaims(Narrowed(byDevices)), PermissionCodes.DashboardsView);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await registry.RecheckAsync(_ => new HashSet<string>(PermissionCodes.All)).WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo(
            [AdminHubGroups.Permission(PermissionCodes.DashboardsView), AdminHubGroups.HelperReaders]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_narrowed_token_that_may_not_read_helpers_joins_no_helper_group(bool byDevices)
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(new AdminConnectionRegistry(), userId, TokenClaims(Narrowed(byDevices)), PermissionCodes.EgressView);

        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        JoinedGroups(groups).Should().BeEquivalentTo([AdminHubGroups.Permission(PermissionCodes.EgressView)]);
    }

    [Fact]
    public async Task A_token_connection_leaves_the_helper_groups_when_its_owner_may_no_longer_read_helpers()
    {
        var userId = Guid.NewGuid();
        var registry = new AdminConnectionRegistry();
        var (hub, groups) = Build(registry, userId, TokenClaims(), PermissionCodes.DashboardsView, PermissionCodes.HomeManage);
        await hub.OnConnectedAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.HomeManage }).WaitAsync(TimeSpan.FromSeconds(5));

        Removed(groups).Should().Contain([AdminHubGroups.HelperReaders, AdminHubGroups.HelperReader(userId)]);
    }

    [Theory]
    [InlineData(PermissionCodes.DashboardsView)]
    [InlineData(PermissionCodes.HelpersManage)]
    [InlineData(PermissionCodes.DashboardsView, PermissionCodes.HelpersManage)]
    public void The_helper_permissions_open_no_group_of_an_alert_they_do_not_let_the_user_view(params string[] held)
    {
        var userId = Guid.NewGuid();
        var permissions = held.ToHashSet(StringComparer.Ordinal);

        var groups = AdminConnectionRegistry.GroupsFor(userId, permissions);

        groups.Should().NotContain([AdminHubGroups.User(userId), AdminHubGroups.SceneUser(userId)]);
        groups.Should().NotIntersectWith(AlertKindCatalog.All.Values
            .Where(kind => !AlertAccess.MayView(kind.Code, permissions))
            .Select(kind => AdminHubGroups.Permission(kind.ViewPermission)));
    }

    [Fact]
    public void The_permission_to_view_dashboards_alone_opens_no_alert_group()
    {
        var userId = Guid.NewGuid();

        var groups = AdminConnectionRegistry.GroupsFor(userId, [PermissionCodes.DashboardsView]);

        groups.Should().NotContain([AdminHubGroups.User(userId), AdminHubGroups.SceneUser(userId)]);
        groups.Should().NotIntersectWith(
            AlertKindCatalog.All.Values.Select(kind => AdminHubGroups.Permission(kind.ViewPermission)));
    }

    [Fact]
    public void SignalR_can_activate_the_hub_from_the_container()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSignalR().Services
            .AddSingleton<AdminConnectionRegistry>()
            .BuildServiceProvider();
        var activator = provider.GetRequiredService<IHubActivator<AdminUpdatesHub>>();

        var hub = activator.Create();

        hub.Should().NotBeNull();
        activator.Release(hub);
    }

    private static PatScope Narrowed(bool byDevices) => byDevices
        ? new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] })
        : new PatScope(PatPermissionFilter.Explicit([PermissionCodes.DashboardsView, PermissionCodes.EgressView]), PatScope.FullAccess.Devices);

    private static Claim[] TokenClaims(PatScope? scope = null) =>
    [
        new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
        new(PatScopeClaims.ScopeJsonClaim, PatScopeJson.Serialize(scope ?? PatScope.FullAccess))
    ];

    private static string[] Removed(IGroupManager groups) =>
        groups.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IGroupManager.RemoveFromGroupAsync))
            .Select(call => (string)call.GetArguments()[1]!).ToArray();

    private static string[] JoinedGroups(IGroupManager groups) =>
        groups.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IGroupManager.AddToGroupAsync))
            .Select(call => (string)call.GetArguments()[1]!).ToArray();

    private static (AdminUpdatesHub Hub, IGroupManager Groups) Build(AdminConnectionRegistry registry, Guid userId, params string[] permissions) =>
        Build(registry, userId, [], permissions);

    private static (AdminUpdatesHub Hub, IGroupManager Groups) Build(AdminConnectionRegistry registry, Guid userId, Claim[] extraClaims, params string[] permissions)
    {
        var hubContext = Substitute.For<IHubContext<AdminUpdatesHub>>();
        var groups = Substitute.For<IGroupManager>();
        hubContext.Groups.Returns(groups);
        var hub = new AdminUpdatesHub(registry, hubContext);
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("connection");
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        claims.AddRange(extraClaims);
        claims.AddRange(permissions.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)));
        context.User.Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
        hub.Context = context;
        hub.Groups = groups;
        return (hub, groups);
    }
}
