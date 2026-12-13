using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class LocalHostedPoolsFeedSubscriptionTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private static bool? FeedSubscribedIn(FeedEndpointRig rig)
    {
        var presence = Substitute.For<IPoolPresence>();
        presence.Live().Returns([new PoolPresence(
            new PoolReplica("garage", rig.ReplicaId, 4242, Substitute.For<IPoolCaller>(), CancellationToken.None), Start, true)]);
        var placements = Substitute.For<IPoolPlacements>();
        placements.RunningPools().Returns(new Dictionary<Guid, string>());
        var local = new LocalHostedPools(
            presence, TestPoolLaunches.Child(), placements, Substitute.For<IPluginInstanceManager>(), Substitute.For<IPluginAssemblyChangeStore>(),
            replica => rig.Handles.Holds<PooledFeedSubscription>(new PoolReplicaId(replica)));
        return local.Current().Single().FeedSubscribed;
    }

    [Fact]
    public async Task A_pool_replica_with_an_open_feed_subscription_reports_it_until_the_subscription_is_closed()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        FeedSubscribedIn(rig).Should().BeFalse();

        var subscriptionId = await rig.SubscribeAsync(bound);
        FeedSubscribedIn(rig).Should().BeTrue();

        await rig.UnsubscribeAsync(bound, subscriptionId);
        FeedSubscribedIn(rig).Should().BeFalse();
    }

    [Fact]
    public async Task A_typed_feed_subscription_counts_as_a_feed_subscription()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();

        await rig.SubscribeAsync(bound, FeedKind.Typed);

        FeedSubscribedIn(rig).Should().BeTrue();
    }

    [Fact]
    public async Task Unbinding_the_instance_ends_the_report_of_its_feed_subscription()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        await rig.SubscribeAsync(bound);
        FeedSubscribedIn(rig).Should().BeTrue();

        rig.Bindings.Unbind(bound.Binding);

        FeedSubscribedIn(rig).Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_replica_with_only_other_handles_reports_no_feed_subscription()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        var bound = rig.Bind();
        rig.Handles.Open(bound.Binding, new OtherHandle(), closeWhenIdle: false);

        FeedSubscribedIn(rig).Should().BeFalse();
    }

    [Fact]
    public async Task A_feed_subscription_of_another_pool_replica_is_not_this_replicas()
    {
        await using var rig = await FeedEndpointRig.StartAsync();
        await using var other = await FeedEndpointRig.StartAsync();
        await other.SubscribeAsync(other.Bind());

        FeedSubscribedIn(other).Should().BeTrue();
        FeedSubscribedIn(rig).Should().BeFalse();
        rig.Handles.Holds<PooledFeedSubscription>(other.ReplicaId).Should().BeFalse();
    }

    private sealed class OtherHandle : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
