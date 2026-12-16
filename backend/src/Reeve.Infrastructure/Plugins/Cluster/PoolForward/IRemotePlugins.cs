using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

public interface IRemotePlugins
{
    bool TableKnown { get; }

    RemotePlugin? Find(Guid instanceId);

    IReadOnlyList<RemotePlugin> All();
}

public sealed record RemotePlugin(Guid InstanceId, string PluginTypeId, string PoolId, bool HttpEndpoints, IReevePlugin Plugin);
