using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PooledGrants
{
    public static bool Allows(IGeneration? generation, IPluginFactory? factory, string pluginTypeId, string code)
    {
        if (generation is null || factory is null)
        {
            return false;
        }

        var entry = generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Types.GetValueOrDefault(PluginTypeState.Fold(pluginTypeId));
        if (PluginTypeState.Uninstalled(entry))
        {
            return false;
        }

        var repositoryId = entry?.RepositoryId ?? PluginGrant.BundledRepositoryId;
        var stored = generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Lookup(repositoryId, pluginTypeId);
        return PluginEffectiveGrant.Resolve(repositoryId, PluginRequestedPermissionsResolver.FromFactory(factory), stored).Codes.Contains(code);
    }
}
