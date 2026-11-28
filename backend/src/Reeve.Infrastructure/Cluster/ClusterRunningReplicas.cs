using Reeve.Application.Abstractions;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster;

public sealed class ClusterRunningReplicas(IClusterStatus status, TimeProvider time) : IRunningReplicas
{
    internal static readonly TimeSpan Bound = ClusterStatusReads.Bound;

    public async Task<IReadOnlySet<string>> ReadAsync(CancellationToken cancellationToken)
    {
        var roster = await ClusterStatusReads.ReadBoundedAsync(status, time, cancellationToken).ConfigureAwait(false);
        return roster.Members
            .Where(ReplicaRunning.IsRunning)
            .Select(member => member.ReplicaId)
            .ToHashSet(StringComparer.Ordinal);
    }
}
