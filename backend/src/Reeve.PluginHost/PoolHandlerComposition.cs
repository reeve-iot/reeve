using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost;

internal static class PoolHandlerComposition
{
    public static void Register(
        IPoolHandlers handlers,
        PoolInstanceHost instances,
        PoolTypeHost types,
        IReadOnlyList<IPoolInstanceEndpoints> endpointSets,
        IReadOnlyList<IPoolTypeEndpoints> typeEndpointSets)
    {
        instances.Register(handlers);
        foreach (var endpoints in endpointSets)
        {
            endpoints.Register(handlers, instances);
        }

        types.Register(handlers);
        foreach (var endpoints in typeEndpointSets)
        {
            endpoints.Register(handlers, types, instances);
        }
    }
}
