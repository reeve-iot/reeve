namespace Reeve.Application.Bootstrap;

public interface IRecoveryReplicaIdentity
{
    string ReplicaId { get; }
}

public sealed class RecoveryReplicaIdentity : IRecoveryReplicaIdentity
{
    public RecoveryReplicaIdentity(string replicaId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replicaId);
        ReplicaId = replicaId.Trim();
    }

    public string ReplicaId { get; }
}
