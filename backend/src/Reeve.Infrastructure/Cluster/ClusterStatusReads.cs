using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster;

internal static class ClusterStatusReads
{
    internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    public static async Task<ClusterStatusRead> ReadBoundedAsync(IClusterStatus status, TimeProvider time, CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(Bound, time);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            return await status.ReadAsync(call.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The cluster roster was not read within {Bound}.", ex);
        }
    }
}
