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
        if (assignments.PoolOf(pluginTypeId) is not { } poolId)
            return null;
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

    public bool IsUnplaced(string pluginTypeId) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory && assignments.PoolOf(pluginTypeId) is null;

    public bool RunsInConnectingPool(string pluginTypeId) =>
        PooledPoolOf(pluginTypeId) is { } poolId && launches.Connects(poolId);

    public bool Carries(string pluginTypeId, StandingPluginFault standing) =>
        pluginRegistry.Find(pluginTypeId) is PooledPluginFactory
        && assignments.PoolOf(pluginTypeId) is { } poolId
        && string.Equals(standing.AwayPoolId, poolId, StringComparison.Ordinal);

    private bool StillComingUp(string poolId, PoolPresence present)
    {
        var now = time.GetUtcNow();
        if (launches.Connects(poolId))
            return hostStart.At is not { } startedAt || now - startedAt < PooledPlugin.FirstDialWindow;
        return now - present.Since < PooledPlugin.PoolComesUp;
    }
}
