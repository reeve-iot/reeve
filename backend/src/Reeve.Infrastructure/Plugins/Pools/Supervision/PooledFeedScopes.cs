using Reeve.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal class PooledFeedScopes(IClusterGenerations generations, PluginRegistry registry)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, PluginDeviceTypeScope?> scopes = new(StringComparer.Ordinal);
    private IGeneration? cachedFor;

    public virtual PluginDeviceTypeScope? Of(string pluginTypeId)
    {
        var generation = generations.Current;
        if (generation is null)
        {
            return null;
        }

        lock (gate)
        {
            if (!ReferenceEquals(cachedFor, generation))
            {
                scopes.Clear();
                cachedFor = generation;
            }

            if (!scopes.TryGetValue(pluginTypeId, out var scope))
            {
                scope = Resolve(generation, pluginTypeId);
                scopes[pluginTypeId] = scope;
            }

            return scope;
        }
    }

    private PluginDeviceTypeScope? Resolve(IGeneration generation, string pluginTypeId) =>
        PooledGrants.DeviceReadScopeOf(generation, registry.FindRegistered(pluginTypeId)?.Factory, pluginTypeId);
}
