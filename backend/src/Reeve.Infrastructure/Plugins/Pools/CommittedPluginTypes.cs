using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

internal static class CommittedPluginTypes
{
    public static string? Of(IClusterGenerations generations, Guid instanceId) =>
        generations.Current?.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).KeyState(instanceId).PluginTypeId;
}
