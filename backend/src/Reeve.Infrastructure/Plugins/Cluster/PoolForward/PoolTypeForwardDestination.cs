using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed record PoolTypeForwardDestination(ReplicaProcess Host, string PoolId, Guid PoolReplicaId, string PluginTypeId);
