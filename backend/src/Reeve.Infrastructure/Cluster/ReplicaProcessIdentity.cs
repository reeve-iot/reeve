namespace Reeve.Infrastructure.Cluster;

public sealed record ReplicaProcess(string ReplicaId, Guid ProcessId);

public sealed class ReplicaProcessIdentity(IReplicaIdentity replicaIdentity)
{
    public ReplicaProcess Local { get; } = new(replicaIdentity.ReplicaId, Guid.NewGuid());
}
