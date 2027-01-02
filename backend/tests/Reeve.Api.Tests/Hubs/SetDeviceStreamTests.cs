using AwesomeAssertions;
using NSubstitute;
using Reeve.Api.Contracts.Changes;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Hubs;

public sealed class SetDeviceStreamTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public async Task Muting_ends_every_group_of_changes_and_values_and_keeps_what_wakes_the_phone()
    {
        var rig = new DeviceHubRig(UserId, [], PermissionCodes.DevicesView, PermissionCodes.HelpersManage);
        await rig.Hub.OnConnectedAsync();

        await rig.Hub.SetDeviceStream(false);

        rig.Held.Should().BeEquivalentTo([InboxHubGroups.ForUser(UserId), BabyMonitorHubGroups.ForUser(UserId)]);
        rig.Registry.Listening().Should().BeEmpty();
    }

    [Fact]
    public async Task Unmuting_joins_them_again()
    {
        var rig = new DeviceHubRig(UserId, [], PermissionCodes.DevicesView);
        await rig.Hub.OnConnectedAsync();
        var before = rig.Held.ToArray();
        await rig.Hub.SetDeviceStream(false);

        await rig.Hub.SetDeviceStream(true);

        rig.Held.Should().BeEquivalentTo(before);
        rig.Held.Should().Contain([DeviceViewers.GroupName(UserId), ChangeGroups.Kind(ChangeKind.Device)]);
    }

    [Fact]
    public async Task A_caller_without_a_user_is_left_alone()
    {
        var rig = new DeviceHubRig(null, []);
        await rig.Hub.OnConnectedAsync();

        await rig.Hub.SetDeviceStream(false);

        rig.Groups.ReceivedCalls().Should().BeEmpty();
    }
}
