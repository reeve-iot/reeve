using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PooledGrants
{
    public static bool Allows(IGeneration? generation, IPluginFactory? factory, string pluginTypeId, string code) =>
        generation is not null
        && factory?.RequestedPermissions.Contains(code) == true
        && generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).KeyState(pluginTypeId).ByRepository.Values
            .Any(row => row.Codes.Contains(code));
}
