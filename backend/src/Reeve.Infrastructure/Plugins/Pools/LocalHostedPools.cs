using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class LocalHostedPools(
    IPoolPresence presence,
    IPoolPlacements placements,
    IPluginInstanceManager manager,
    IPluginAssemblyChangeStore changes,
    Func<Guid, bool>? holdsFeedSubscription = null)
{
    public IReadOnlyList<HostedPoolStatus> Current()
    {
        var running = placements.RunningPools();
        var pools = new List<HostedPoolStatus>();
        foreach (var live in presence.Live())
        {
            if (live.Replica is not { } replica)
            {
                continue;
            }

            var instances = new List<HostedInstanceStatus>();
            foreach (var (instanceId, poolId) in running)
            {
                if (string.Equals(poolId, replica.PoolId, StringComparison.Ordinal)
                    && manager.GetPluginIncarnation(instanceId) is { Plugin: not Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance } incarnation)
                {
                    instances.Add(Entry(instanceId, incarnation));
                }
            }

            pools.Add(new HostedPoolStatus(
                replica.PoolId, replica.ReplicaId.Value, live.Since, PoolBuild.Current,
                [.. instances.OrderBy(instance => instance.InstanceId)],
                holdsFeedSubscription?.Invoke(replica.ReplicaId.Value)));
        }

        return [.. pools.OrderBy(pool => pool.PoolId, StringComparer.Ordinal)];
    }

    private HostedInstanceStatus Entry(Guid instanceId, PluginIncarnation incarnation)
    {
        if (incarnation.Plugin is not IPooledInstance pooled || manager.GetPluginTypeId(instanceId) is not { } pluginTypeId)
        {
            return new HostedInstanceStatus(instanceId, incarnation.Number);
        }

        var facts = pooled.Facts;
        var assemblyPath = manager.GetLoadedAssemblyPath(instanceId);
        return new HostedInstanceStatus(
            instanceId,
            incarnation.Number,
            pluginTypeId,
            [.. pooled.Contracts.Order(StringComparer.Ordinal)],
            facts.DiscoveryProviderType,
            facts.OnboardingKind,
            facts.OnboardingDisplayName,
            facts.PluginVersion,
            manager.IsPermissionGranted(instanceId, PluginPermissions.HttpEndpoints),
            string.IsNullOrEmpty(assemblyPath) ? null : manager.GetLoadedAssemblySha(assemblyPath),
            string.IsNullOrEmpty(assemblyPath) ? null : changes.GetPendingSha(assemblyPath));
    }
}
