using Orleans.Runtime;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendSilos(IBackendCluster cluster, TimeProvider time) : IBackendSilos
{
    public async Task<int> CountActiveAsync(CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(ClusterStatusReads.Bound, time);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            var hosts = await cluster.Grains.GetGrain<IManagementGrain>(0).GetHosts(onlyActive: true, call.Token)
                .WaitAsync(call.Token).ConfigureAwait(false);
            return hosts.Count;
        }
        catch (OperationCanceledException ex) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The active silos were not counted within {ClusterStatusReads.Bound}.", ex);
        }
    }
}
