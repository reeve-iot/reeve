using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Contracts.Changes;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Hubs;

public sealed class DeviceHubTokenScopeTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    public static TheoryData<string> ScopesNarrowerThanTheOwner => new()
    {
        PatScopeJson.Serialize(new PatScope(PatPermissionFilter.Explicit([PermissionCodes.RoomsView]), new PatDeviceFilter { Mode = PatDeviceFilterMode.All })),
        PatScopeJson.Serialize(new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] })),
        "{not json",
    };

    [Theory]
    [MemberData(nameof(ScopesNarrowerThanTheOwner))]
    public async Task A_token_narrower_than_its_owner_hears_only_its_kinds_and_joins_no_group_of_its_owner(string scopeJson)
    {
        var rig = new DeviceHubRig(UserId, Token(scopeJson), PermissionCodes.RoomsView);

        await rig.Hub.OnConnectedAsync();

        rig.Held.Should().Contain(ChangeGroups.Kind(ChangeKind.Room));
        rig.Held.Should().NotContain(
        [
            DeviceViewers.GroupName(UserId), BabyMonitorHubGroups.ForUser(UserId), InboxHubGroups.ForUser(UserId),
            ChangeGroups.Own(ChangeKind.Notification), ChangeGroups.OwnedBy(ChangeKind.Notification, UserId),
            ChangeGroups.Kind(ChangeKind.Device), ChangeGroups.Kind(ChangeKind.Geofence), HelperHubGroups.Reader(UserId),
        ]);
    }

    [Fact]
    public async Task A_token_that_stands_in_for_its_owner_joins_its_owners_groups_but_not_the_baby_monitor()
    {
        var rig = new DeviceHubRig(UserId, Token(PatScopeJson.Serialize(PatScope.FullAccess)), PermissionCodes.DevicesView);

        await rig.Hub.OnConnectedAsync();

        rig.Held.Should().Contain([DeviceViewers.GroupName(UserId), InboxHubGroups.ForUser(UserId), ChangeGroups.Own(ChangeKind.Notification)]);
        rig.Held.Should().NotContain(BabyMonitorHubGroups.ForUser(UserId));
    }

    [Fact]
    public async Task A_session_joins_the_groups_of_what_it_may_read_and_of_what_is_its_own()
    {
        var rig = new DeviceHubRig(UserId, [], PermissionCodes.UsersManage);

        await rig.Hub.OnConnectedAsync();

        rig.Held.Should().Contain(
        [
            DeviceViewers.GroupName(UserId), BabyMonitorHubGroups.ForUser(UserId), ChangeGroups.Kind(ChangeKind.User),
            ChangeGroups.Own(ChangeKind.Preferences), ChangeGroups.OwnedBy(ChangeKind.Preferences, UserId),
            ChangeGroups.Kind(ChangeKind.Home), ChangeGroups.Kind(ChangeKind.Widget),
        ]);
        rig.Held.Should().NotContain([ChangeGroups.OwnedBy(ChangeKind.User, UserId), ChangeGroups.Kind(ChangeKind.Room)]);
    }

    [Fact]
    public async Task A_permission_lost_ends_its_kind()
    {
        var rig = new DeviceHubRig(UserId, [], PermissionCodes.RoomsView, PermissionCodes.GeofencesView);
        await rig.Hub.OnConnectedAsync();

        await rig.Registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.GeofencesView });

        rig.Held.Should().Contain(ChangeGroups.Kind(ChangeKind.Geofence));
        rig.Held.Should().NotContain(ChangeGroups.Kind(ChangeKind.Room));
    }

    [Fact]
    public async Task A_token_never_gains_a_kind_its_claims_did_not_carry()
    {
        var rig = new DeviceHubRig(UserId, Token(PatScopeJson.Serialize(PatScope.FullAccess)), PermissionCodes.RoomsView);
        await rig.Hub.OnConnectedAsync();

        await rig.Registry.RecheckAsync(_ => new HashSet<string> { PermissionCodes.RoomsView, PermissionCodes.GeofencesView });

        rig.Held.Should().NotContain(ChangeGroups.Kind(ChangeKind.Geofence));
    }

    [Theory]
    [InlineData(PermissionCodes.HelpersManage)]
    [InlineData(PermissionCodes.DashboardsView)]
    public async Task A_session_holding_a_helper_read_permission_joins_the_helper_groups_until_it_loses_it(string permission)
    {
        var rig = new DeviceHubRig(UserId, [], permission);
        await rig.Hub.OnConnectedAsync();

        rig.Held.Should().Contain([HelperHubGroups.Readers, HelperHubGroups.Reader(UserId)]);

        await rig.Registry.RecheckAsync(_ => new HashSet<string>());

        rig.Held.Should().NotContain([HelperHubGroups.Readers, HelperHubGroups.Reader(UserId), HelperHubGroups.Managers]);
    }

    [Fact]
    public async Task A_token_that_stands_in_for_its_owner_joins_both_helper_groups()
    {
        var rig = new DeviceHubRig(UserId, Token(PatScopeJson.Serialize(PatScope.FullAccess)), PermissionCodes.DashboardsView);

        await rig.Hub.OnConnectedAsync();

        rig.Held.Should().Contain([HelperHubGroups.Readers, HelperHubGroups.Reader(UserId)]);
    }

    [Fact]
    public async Task A_narrowed_token_that_may_read_helpers_never_joins_the_helper_group_of_its_owner()
    {
        var scope = new PatScope(PatPermissionFilter.Explicit([PermissionCodes.DashboardsView]), PatScope.FullAccess.Devices);
        var rig = new DeviceHubRig(UserId, Token(PatScopeJson.Serialize(scope)), PermissionCodes.DashboardsView);
        await rig.Hub.OnConnectedAsync();

        await rig.Registry.RecheckAsync(_ => new HashSet<string>(PermissionCodes.All));

        rig.Held.Should().Contain(HelperHubGroups.Readers);
        rig.Held.Should().NotContain(HelperHubGroups.Reader(UserId));
    }

    [Fact]
    public async Task A_disconnect_forgets_the_connection()
    {
        var rig = new DeviceHubRig(UserId, [], PermissionCodes.RoomsView);
        await rig.Hub.OnConnectedAsync();

        await rig.Hub.OnDisconnectedAsync(null);

        rig.Registry.Count.Should().Be(0);
    }

    [Fact]
    public void SignalR_can_activate_the_hub_from_the_container()
    {
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSignalR().Services
            .AddSingleton<DeviceConnectionRegistry>()
            .BuildServiceProvider();
        var activator = provider.GetRequiredService<IHubActivator<DeviceUpdatesHub>>();

        var hub = activator.Create();

        hub.Should().NotBeNull();
        activator.Release(hub);
    }

    private static Claim[] Token(string scopeJson) =>
        [new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()), new(PatScopeClaims.ScopeJsonClaim, scopeJson)];
}
