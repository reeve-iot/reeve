using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal class PooledFeedScopes(IConfigView<PluginConfig> view, PluginRegistry registry)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, PluginDeviceTypeScope?> scopes = new(StringComparer.Ordinal);
    private PluginConfig? cachedFor;

    public virtual PluginDeviceTypeScope? Of(string pluginTypeId)
    {
        var config = view.TryGet();
        if (config is null)
        {
            return null;
        }

        lock (gate)
        {
            if (!ReferenceEquals(cachedFor, config))
            {
                scopes.Clear();
                cachedFor = config;
            }

            if (!scopes.TryGetValue(pluginTypeId, out var scope))
            {
                scope = Resolve(config, pluginTypeId);
                scopes[pluginTypeId] = scope;
            }

            return scope;
        }
    }

    private PluginDeviceTypeScope? Resolve(PluginConfig config, string pluginTypeId) =>
        PooledGrants.DeviceReadScopeOf(config, registry.FindRegistered(pluginTypeId)?.Factory, pluginTypeId);
}
