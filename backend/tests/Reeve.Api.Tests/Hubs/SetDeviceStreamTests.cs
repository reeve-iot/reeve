using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Application.Devices;

namespace Reeve.Api.Tests.Hubs;

public sealed class SetDeviceStreamTests
{
    private static (DeviceUpdatesHub Hub, IGroupManager Groups) Build(string? userIdentifier)
    {
        var hub = new DeviceUpdatesHub(
            Substitute.For<IUserConnectionRegistry>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceUpdatesHub>.Instance);
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-1");
        context.UserIdentifier.Returns(userIdentifier);
        var groups = Substitute.For<IGroupManager>();
        hub.Context = context;
        hub.Groups = groups;
        return (hub, groups);
    }

    [Fact]
    public async Task Muting_takes_the_connection_out_of_its_users_device_group()
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(userId.ToString());

        await hub.SetDeviceStream(false);

        await groups.Received(1).RemoveFromGroupAsync("conn-1", DeviceViewers.GroupName(userId), Arg.Any<CancellationToken>());
        await groups.DidNotReceiveWithAnyArgs().AddToGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task Unmuting_puts_the_connection_back_in_its_users_device_group()
    {
        var userId = Guid.NewGuid();
        var (hub, groups) = Build(userId.ToString());

        await hub.SetDeviceStream(true);

        await groups.Received(1).AddToGroupAsync("conn-1", DeviceViewers.GroupName(userId), Arg.Any<CancellationToken>());
        await groups.DidNotReceiveWithAnyArgs().RemoveFromGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_caller_without_a_user_is_left_alone()
    {
        var (hub, groups) = Build(null);

        await hub.SetDeviceStream(false);

        groups.ReceivedCalls().Should().BeEmpty();
    }
}
