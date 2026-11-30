using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;

namespace Reeve.Api.Tests.Realtime;

public sealed class SignalRLogicalDeviceRealtimeNotifierGroupRoutingTests
{
    private readonly IHubClients clients = Substitute.For<IHubClients>();
    private readonly IClientProxy proxy = Substitute.For<IClientProxy>();
    private readonly List<IReadOnlyList<string>> groupSends = [];

    public SignalRLogicalDeviceRealtimeNotifierGroupRoutingTests()
    {
        clients.Groups(Arg.Do<IReadOnlyList<string>>(groups => groupSends.Add(groups.ToArray()))).Returns(proxy);
        clients.Group(Arg.Any<string>()).Returns(proxy);
    }

    private SignalRLogicalDeviceRealtimeNotifier CreateNotifier(IReadOnlyDictionary<Guid, DeviceViewers> snapshot)
    {
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var snapshotProvider = Substitute.For<IDeviceViewerSnapshotProvider>();
        snapshotProvider.TryGetViewers(Arg.Any<Guid>()).Returns(call => snapshot.GetValueOrDefault(call.Arg<Guid>()));
        return new SignalRLogicalDeviceRealtimeNotifier(hubContext, snapshotProvider);
    }

    [Fact]
    public async Task Removal_is_sent_once_to_exactly_the_authorized_users_groups()
    {
        var deviceId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>
        {
            [deviceId] = DeviceViewers.From([alice, bob]),
            [Guid.NewGuid()] = DeviceViewers.From([outsider]),
        });

        var payload = new LogicalDeviceRemovedEvent(deviceId);
        await notifier.NotifyLogicalDeviceRemovedAsync(payload);

        groupSends.Should().ContainSingle()
            .Which.Should().BeEquivalentTo([DeviceViewers.GroupName(alice), DeviceViewers.GroupName(bob)]);
        groupSends.SelectMany(g => g).Should().NotContain(DeviceViewers.GroupName(outsider));
        clients.DidNotReceive().Group(Arg.Any<string>());
        await proxy.Received(1).SendCoreAsync(
            DeviceUpdatesHub.LogicalDeviceRemovedMethod,
            Arg.Is<object?[]>(args => args.Length == 1 && ReferenceEquals(args[0], payload)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_sends_nothing()
    {
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>());

        await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(Guid.NewGuid()));

        groupSends.Should().BeEmpty();
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_device_nobody_may_see_sends_nothing()
    {
        var deviceId = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers> { [deviceId] = DeviceViewers.From([]) });

        await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(deviceId));

        groupSends.Should().BeEmpty();
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }
}
