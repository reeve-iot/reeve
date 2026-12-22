using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal class PooledFeedScopes(IConfigView<PluginConfig> config, PluginRegistry registry)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, PluginDeviceTypeScope?> scopes = new(StringComparer.Ordinal);
    private PluginConfig? cachedFor;

    public virtual PluginDeviceTypeScope? Of(string pluginTypeId)
    {
        var current = config.TryGet();
        if (current is null)
        {
            return null;
        }

        lock (gate)
        {
            if (!ReferenceEquals(cachedFor, current))
            {
                scopes.Clear();
                cachedFor = current;
            }

            if (!scopes.TryGetValue(pluginTypeId, out var scope))
            {
                scope = Resolve(current, pluginTypeId);
                scopes[pluginTypeId] = scope;
            }

            return scope;
        }
    }

    private PluginDeviceTypeScope? Resolve(PluginConfig current, string pluginTypeId) =>
        PooledGrants.DeviceReadScopeOf(current, registry.FindRegistered(pluginTypeId)?.Factory, pluginTypeId);
}
