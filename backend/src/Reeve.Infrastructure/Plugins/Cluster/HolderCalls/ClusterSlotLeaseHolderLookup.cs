using Reeve.Cluster;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

public sealed class ClusterSlotLeaseHolderLookup(Lazy<IClusterSlots> slots) : IPluginLeaseHolderLookup
{
    public async Task<string?> FindHolderReplicaAsync(string leaseKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(leaseKey);
        var holders = await slots.Value.ReadHoldersAsync(leaseKey, cancellationToken).ConfigureAwait(false);
        return holders is [var single] ? single.ReplicaId : null;
    }
}
