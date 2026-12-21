namespace Reeve.Infrastructure.BackendCluster;

public sealed record ReplicaInfo(string ReplicaId, string Build, string Address, DateTimeOffset StartedAt);
