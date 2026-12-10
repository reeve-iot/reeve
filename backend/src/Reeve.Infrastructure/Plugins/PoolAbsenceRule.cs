using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins;

public sealed record PoolAbsence(string PoolId, PoolPresence Presence);

public sealed class PoolAbsenceRule(
    PluginRegistry pluginRegistry,
    IPoolAssignments assignments,
    IPoolPresence poolPresence,
    TimeProvider time,
    HostStartMoment hostStart,
    PoolLaunches launches)
{
    public PoolAbsence? Of(string pluginTypeId, StandingPluginFault? standing)
    {
        if (pluginRegistry.Find(pluginTypeId) is not PooledPluginFactory)
            return null;
        var poolId = assignments.PoolOf(pluginTypeId);
        if (launches.Connects(poolId) && standing is not null && !string.Equals(standing.AwayPoolId, poolId, StringComparison.Ordinal))
            return null;
        var present = poolPresence.Of(poolId);
        if (present.Replica is not null)
            return null;
        if (!present.EverPublished && StillComingUp(poolId, present))
            return null;
        return new PoolAbsence(poolId, present);
    }

    private bool StillComingUp(string poolId, PoolPresence present)
    {
        var now = time.GetUtcNow();
        if (launches.Connects(poolId))
            return hostStart.At is not { } startedAt || now - startedAt < PooledPlugin.FirstDialWindow;
        return now - present.Since < PooledPlugin.PoolComesUp;
    }
}
