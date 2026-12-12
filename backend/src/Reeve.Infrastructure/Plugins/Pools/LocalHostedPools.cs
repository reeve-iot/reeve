using Reeve.Application.ReplicaStatus;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class LocalHostedPools(
    IPoolPresence presence,
    PoolLaunches launches,
    IPoolPlacements placements,
    IPluginInstanceManager manager)
{
    public IReadOnlyList<HostedPoolStatus> Current()
    {
        var running = placements.RunningPools();
        var pools = new List<HostedPoolStatus>();
        foreach (var live in presence.Live())
        {
            if (live.Replica is not { } replica || !launches.Connects(replica.PoolId))
            {
                continue;
            }

            var instances = new List<HostedInstanceStatus>();
            foreach (var (instanceId, poolId) in running)
            {
                if (string.Equals(poolId, replica.PoolId, StringComparison.Ordinal)
                    && manager.GetPluginIncarnation(instanceId) is { } incarnation)
                {
                    instances.Add(new HostedInstanceStatus(instanceId, incarnation.Number));
                }
            }

            pools.Add(new HostedPoolStatus(
                replica.PoolId, replica.ReplicaId.Value, live.Since, PoolBuild.Current,
                [.. instances.OrderBy(instance => instance.InstanceId)]));
        }

        return [.. pools.OrderBy(pool => pool.PoolId, StringComparer.Ordinal)];
    }
}
