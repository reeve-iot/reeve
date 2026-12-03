using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Instances;

namespace Reeve.PluginHost;

internal static class PoolEndpointSets
{
    public static IReadOnlyList<IPoolInstanceEndpoints> All { get; } =
        [new PeerCallEndpoints(), new FeedInstanceEndpoints(), new LeaseInstanceEndpoints()];
}
