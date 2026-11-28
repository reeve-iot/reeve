namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

public interface IPluginLeaseHolderLookup
{
    Task<string?> FindHolderReplicaAsync(string leaseKey, CancellationToken cancellationToken);
}
