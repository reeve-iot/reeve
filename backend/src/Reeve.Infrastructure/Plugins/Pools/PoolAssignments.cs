using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolAssignments(IConfigView<PluginConfig> config) : IPoolAssignments
{
    public string? PoolOf(string pluginTypeId) =>
        config.TryGet()?.Assignments.TryPoolOf(pluginTypeId);
}
