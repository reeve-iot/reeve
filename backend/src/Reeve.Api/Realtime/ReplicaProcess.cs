using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Realtime;

public readonly record struct ReplicaProcess(string ReplicaId, DateTimeOffset StartedAt)
{
    public static ReplicaProcess Of(ReplicaInfo replica) => new(replica.ReplicaId, replica.StartedAt);

    public bool IsActiveIn(IBackendReplicas replicas) => replicas.Active.Select(Of).Contains(this);
}
