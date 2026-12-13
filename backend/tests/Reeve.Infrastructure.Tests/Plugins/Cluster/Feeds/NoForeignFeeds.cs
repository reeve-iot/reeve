using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.Feeds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds;

internal static class NoForeignFeeds
{
    public static PooledFeedStateReceiver Receiver() =>
        new(new FakeClusterBus(), new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance), NullLogger<PooledFeedStateReceiver>.Instance);

    public static IPoolHostRule Rule() => FixedPoolHostRule.Never();

    public static Func<PluginRegistry> Registry() =>
        () => new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
}
