namespace Reeve.Infrastructure.BackendCluster;

public interface IBackendReplicas
{
    ReplicaInfo Self { get; }

    IReadOnlyList<ReplicaInfo> Active { get; }

    event Action Changed;
}
