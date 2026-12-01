using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaProcessIdentity(IReplicaIdentity replicaIdentity)
{
    public ReplicaProcess Local { get; } = new(replicaIdentity.ReplicaId, Guid.NewGuid());
}
