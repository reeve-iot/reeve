using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins;

public sealed record PoolAbsence(string PoolId);

public sealed class PoolAbsenceRule(
    PluginRegistry pluginRegistry,
    IPoolAssignments assignments,
    Func<IPoolClientRoster> clients)
{
    public PoolAbsence? Of(string pluginTypeId, StandingPluginFault? standing)
    {
        if (pluginRegistry.Find(pluginTypeId) is not PooledPluginFactory)
            return null;
        if (assignments.PoolOf(pluginTypeId) is not { } poolId)
            return null;
        if (standing is not null && !Carries(pluginTypeId, standing))
            return null;
        return clients().Connected().Any(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal)) ? null : new PoolAbsence(poolId);
    }

    public string? PooledPoolOf(string pluginTypeId) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory ? assignments.PoolOf(pluginTypeId) : null;

    public bool IsUnplaced(string pluginTypeId) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory && assignments.PoolOf(pluginTypeId) is null;

    public bool Carries(string pluginTypeId, StandingPluginFault standing) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory
        && assignments.PoolOf(pluginTypeId) is { } poolId
        && string.Equals(standing.AwayPoolId, poolId, StringComparison.Ordinal);
}
