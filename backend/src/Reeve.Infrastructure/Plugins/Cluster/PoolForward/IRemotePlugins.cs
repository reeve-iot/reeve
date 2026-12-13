using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

public interface IRemotePlugins
{
    bool TableKnown { get; }

    RemotePlugin? Find(Guid instanceId);

    IReadOnlyList<RemotePlugin> All();

    (ReplicaProcess Host, Guid PoolReplicaId)? HostOf(string poolId);
}

public sealed record RemotePlugin(Guid InstanceId, string PluginTypeId, string PoolId, bool HttpEndpoints, IReevePlugin Plugin);
