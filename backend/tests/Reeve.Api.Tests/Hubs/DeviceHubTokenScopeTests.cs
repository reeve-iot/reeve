using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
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

    public static TheoryData<string, string> TokensNarrowerThanTheirOwner => new()
    {
        { "named permissions over every device", PatScopeJson.Serialize(new PatScope(PatPermissionFilter.Explicit([PermissionCodes.DevicesView]), new PatDeviceFilter { Mode = PatDeviceFilterMode.All })) },
        { "every permission over one device", PatScopeJson.Serialize(new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] })) },
        { "every permission over one room", PatScopeJson.Serialize(new PatScope(PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = [Guid.NewGuid()] })) },
        { "a malformed scope", "{not json" },
    };

    [Theory]
    [MemberData(nameof(TokensNarrowerThanTheirOwner))]
    public async Task A_token_narrower_than_its_owner_is_aborted_quietly_and_joins_no_group(string because, string scopeJson)
    {
        Claim[] claims = [new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()), new(PatScopeClaims.ScopeJsonClaim, scopeJson)];
        var (hub, groups, connections) = Build(claims, PermissionCodes.DevicesView);

        var connect = () => hub.OnConnectedAsync();

        await connect.Should().NotThrowAsync(because);
        hub.Context.Received(1).Abort();
        groups.ReceivedCalls().Should().BeEmpty(because);
        connections.ReceivedCalls().Should().BeEmpty(because);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_that_stands_in_for_its_owner_joins_its_owners_device_group_but_not_the_baby_monitor(bool explicitScope)
    {
        Claim[] claims = explicitScope
            ? [new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()), new(PatScopeClaims.ScopeJsonClaim, PatScopeJson.Serialize(PatScope.FullAccess))]
            : [new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString())];
        var (hub, groups, _) = Build(claims, PermissionCodes.DevicesView);

        await hub.OnConnectedAsync();

        hub.Context.DidNotReceive().Abort();
        JoinedGroups(groups).Should().BeEquivalentTo([DeviceViewers.GroupName(UserId)]);
    }

    [Fact]
    public async Task A_session_joins_its_device_and_baby_monitor_groups()
    {
        var (hub, groups, _) = Build([]);

        await hub.OnConnectedAsync();

        hub.Context.DidNotReceive().Abort();
        JoinedGroups(groups).Should().BeEquivalentTo([DeviceViewers.GroupName(UserId), BabyMonitorHubGroups.ForUser(UserId)]);
    }

    private static string[] JoinedGroups(IGroupManager groups) =>
        groups.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IGroupManager.AddToGroupAsync))
            .Select(call => (string)call.GetArguments()[1]!).ToArray();

    private static (DeviceUpdatesHub Hub, IGroupManager Groups, IUserConnectionRegistry Connections) Build(Claim[] extraClaims, params string[] permissions)
    {
        var connections = Substitute.For<IUserConnectionRegistry>();
        var hub = new DeviceUpdatesHub(
            connections,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceUpdatesHub>.Instance);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, UserId.ToString()) };
        claims.AddRange(extraClaims);
        claims.AddRange(permissions.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-1");
        context.UserIdentifier.Returns(UserId.ToString());
        context.User.Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
        var groups = Substitute.For<IGroupManager>();
        hub.Context = context;
        hub.Groups = groups;
        return (hub, groups, connections);
    }
}
