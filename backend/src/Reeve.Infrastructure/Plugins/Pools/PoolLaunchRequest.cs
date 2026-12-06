namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed record PoolLaunchRequest(string PoolId, PoolReplicaId ReplicaId, string HostAssemblyPath);
