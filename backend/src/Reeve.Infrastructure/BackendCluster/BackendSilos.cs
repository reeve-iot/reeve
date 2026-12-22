using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendSilos(IBackendCluster cluster, TimeProvider time) : IBackendSilos
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    public async Task<int> CountActiveAsync(CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(Bound, time);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            var hosts = await cluster.Grains.GetGrain<IManagementGrain>(0).GetHosts(onlyActive: true, call.Token)
                .WaitAsync(call.Token).ConfigureAwait(false);
            return hosts.Count;
        }
        catch (OperationCanceledException ex) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The active silos were not counted within {Bound}.", ex);
        }
    }
}
