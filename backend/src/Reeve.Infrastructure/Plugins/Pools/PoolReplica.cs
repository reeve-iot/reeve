using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed record PoolReplica(string PoolId, PoolReplicaId ReplicaId, int ProcessId, PoolSession Session, CancellationToken Lost);
