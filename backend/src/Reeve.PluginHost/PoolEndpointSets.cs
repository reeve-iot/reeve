using Reeve.PluginHost.Instances;

namespace Reeve.PluginHost;

internal static class PoolEndpointSets
{
    public static IReadOnlyList<IPoolInstanceEndpoints> All { get; } = [new LeaseInstanceEndpoints()];
}
