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
        if (standing is not null && !Carries(pluginTypeId, standing))
            return null;
        var present = poolPresence.Of(poolId);
        if (present.Replica is not null)
            return null;
        if (!present.EverPublished && StillComingUp(poolId, present))
            return null;
        return new PoolAbsence(poolId, present);
    }

    public string? PooledPoolOf(string pluginTypeId) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory ? assignments.PoolOf(pluginTypeId) : null;

    public bool RunsInConnectingPool(string pluginTypeId) =>
        PooledPoolOf(pluginTypeId) is { } poolId && launches.Connects(poolId);

    public bool Carries(string pluginTypeId, StandingPluginFault standing) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory
        && string.Equals(standing.AwayPoolId, assignments.PoolOf(pluginTypeId), StringComparison.Ordinal);

    private bool StillComingUp(string poolId, PoolPresence present)
    {
        var now = time.GetUtcNow();
        if (launches.Connects(poolId))
            return hostStart.At is not { } startedAt || now - startedAt < PooledPlugin.FirstDialWindow;
        return now - present.Since < PooledPlugin.PoolComesUp;
    }
}
