using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureUserLocationFeedBusTests
{
    private static InfrastructureUserLocationFeed Build(FakeClusterBus bus) =>
        new(bus, NullLogger<InfrastructureUserLocationFeed>.Instance);

    [Fact]
    public async Task PublishAsync_routes_to_user_location_updates_channel()
    {
        var bus = new FakeClusterBus();
        var feed = Build(bus);

        var snapshot = new UserLocationSnapshot(Guid.NewGuid(), 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null, []);
        await feed.PublishAsync(snapshot, CancellationToken.None);

        bus.Published.Should().ContainSingle()
            .Which.Channel.Should().Be(ClusterChannels.UserLocationUpdates);
    }

    [Fact]
    public async Task PublishAsync_still_invokes_locally_subscribed_handler_on_the_publisher()
    {
        var bus = new FakeClusterBus();
        var feed = Build(bus);

        var tcs = new TaskCompletionSource<UserLocationSnapshot>();
        feed.Subscribe((snap, _) => { tcs.TrySetResult(snap); return Task.CompletedTask; });

        var snapshot = new UserLocationSnapshot(Guid.NewGuid(), 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null, []);
        await feed.PublishAsync(snapshot, CancellationToken.None);

        var received = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        received.UserId.Should().Be(snapshot.UserId, "the publisher's own handler must receive the snapshot");
    }

    [Fact]
    public async Task Delivered_peer_snapshot_reaches_locally_subscribed_handler()
    {
        var bus = new FakeClusterBus();
        var feed = Build(bus);

        var tcs = new TaskCompletionSource<UserLocationSnapshot>();
        feed.Subscribe((snap, _) => { tcs.TrySetResult(snap); return Task.CompletedTask; });

        var peerSnapshot = new UserLocationSnapshot(Guid.NewGuid(), 0, 0, DateTimeOffset.UtcNow, DeviceKind.Phone, null, []);
        await bus.DeliverAsync(ClusterChannels.UserLocationUpdates, peerSnapshot);

        var received = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        received.UserId.Should().Be(peerSnapshot.UserId, "a peer snapshot delivered via the bus must reach handlers");
    }
}
