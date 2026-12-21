using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendSilos(IBackendCluster cluster) : IBackendSilos
{
    public async Task<int> CountActiveAsync(CancellationToken cancellationToken)
    {
        var hosts = await cluster.Grains.GetGrain<IManagementGrain>(0).GetHosts(onlyActive: true)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        return hosts.Count;
    }
}
