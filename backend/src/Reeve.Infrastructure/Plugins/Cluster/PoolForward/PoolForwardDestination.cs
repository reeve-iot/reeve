using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record PoolForwardDestination(ReplicaProcess Host, string PoolId, Guid PoolReplicaId, Guid InstanceId, long Incarnation);
