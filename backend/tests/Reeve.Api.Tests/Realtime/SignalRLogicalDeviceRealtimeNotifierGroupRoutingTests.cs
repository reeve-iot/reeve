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
    public async Task Removal_is_sent_once_to_exactly_the_handed_viewers_groups()
    {
        var deviceId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers> { [deviceId] = DeviceViewers.From([alice, bob, outsider]) });

        var payload = new LogicalDeviceRemovedEvent(deviceId);
        await notifier.NotifyLogicalDeviceRemovedAsync(payload, DeviceViewers.From([alice, bob]));

        groupSends.Should().ContainSingle()
            .Which.Should().BeEquivalentTo([DeviceViewers.GroupName(alice), DeviceViewers.GroupName(bob)]);
        clients.DidNotReceive().Group(Arg.Any<string>());
        await proxy.Received(1).SendCoreAsync(
            DeviceUpdatesHub.LogicalDeviceRemovedMethod,
            Arg.Is<object?[]>(args => args.Length == 1 && ReferenceEquals(args[0], payload)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_source_removal_is_sent_to_the_handed_viewers()
    {
        var alice = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>());

        await notifier.NotifyPhysicalDeviceRemovedAsync(
            new PhysicalDeviceRemovedEvent(Guid.NewGuid(), Guid.NewGuid(), true), DeviceViewers.From([alice]));

        groupSends.Should().ContainSingle().Which.Should().Equal(DeviceViewers.GroupName(alice));
    }

    [Fact]
    public async Task A_removal_without_viewers_read_before_it_sends_nothing()
    {
        var deviceId = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers> { [deviceId] = DeviceViewers.From([Guid.NewGuid()]) });

        await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(deviceId), null);

        groupSends.Should().BeEmpty();
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_sends_nothing()
    {
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>());

        await notifier.NotifyActiveSourceChangedAsync(new LogicalDeviceActiveSourceChangedEvent(Guid.NewGuid(), null));

        groupSends.Should().BeEmpty();
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_device_nobody_may_see_sends_nothing()
    {
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>());

        await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(Guid.NewGuid()), DeviceViewers.From([]));

        groupSends.Should().BeEmpty();
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }
}
