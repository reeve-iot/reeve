using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed record MatterBridgeLinkConfig(IGeneration Pin, MatterBridgeOptions Options, PluginGrantTypeState Grant)
{
    internal static PluginGrantTypeState GrantKeyStateOf(IGeneration pinned) =>
        pinned.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).KeyState(MatterBridgeWellKnownIds.AdapterType);
}
