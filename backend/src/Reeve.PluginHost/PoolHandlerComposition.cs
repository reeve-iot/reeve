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
        RegisterInstanceSide(handlers, instances, endpointSets);
        RegisterTypeSide(handlers, instances, types, typeEndpointSets);
    }

    public static void RegisterInstanceSide(IPoolHandlers handlers, PoolInstanceHost instances, IReadOnlyList<IPoolInstanceEndpoints> endpointSets)
    {
        instances.Register(handlers);
        foreach (var endpoints in endpointSets)
        {
            endpoints.Register(handlers, instances);
        }
    }

    public static void RegisterTypeSide(IPoolHandlers handlers, PoolInstanceHost instances, PoolTypeHost types, IReadOnlyList<IPoolTypeEndpoints> typeEndpointSets)
    {
        types.Register(handlers);
        foreach (var endpoints in typeEndpointSets)
        {
            endpoints.Register(handlers, types, instances);
        }
    }
}
