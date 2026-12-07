using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolAssignments(IClusterGenerations generations) : IPoolAssignments
{
    public string PoolOf(string pluginTypeId) =>
        generations.Current?.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).TryPoolOf(pluginTypeId)
        ?? PoolIds.Default;
}
