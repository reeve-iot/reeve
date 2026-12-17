using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolInstanceActivity
{
    Task<bool> MayRunAsync(Guid instanceId, CancellationToken cancellationToken);
}

internal sealed class PoolInstanceActivity(PooledProxies proxies, Func<IReplicaRosterReader> roster, IOwnershipCoordinationMode coordination) : IPoolInstanceActivity
{
    public async Task<bool> MayRunAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (proxies.StateOf(instanceId) is { } state && state is not InstanceState.Stopped)
        {
            return true;
        }

        if (!coordination.IsClustered)
        {
            return false;
        }

        try
        {
            var read = await roster().ReadAsync(cancellationToken).ConfigureAwait(false);
            return read.Silent.Count > 0
                || read.Reports.Values.Any(report => report.PluginHealth?.Any(health => health.InstanceId == instanceId && health.SupervisorState is not null) == true);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }
}
