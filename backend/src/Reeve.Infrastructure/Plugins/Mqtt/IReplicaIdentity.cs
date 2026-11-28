using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Plugins.Mqtt;

public interface IReplicaIdentity
{
    string ReplicaId { get; }
}

public sealed class ReplicaIdentity : IReplicaIdentity
{
    public const string EnvVarName = "REPLICA_ID";

    internal ReplicaIdentity(string replicaId) => ReplicaId = replicaId;

    internal ReplicaIdentity(string? envReplicaId, string? configuredReplicaId)
        : this(ReplicaIdResolver.Require(envReplicaId, configuredReplicaId))
    {
    }

    public string ReplicaId { get; }
}
