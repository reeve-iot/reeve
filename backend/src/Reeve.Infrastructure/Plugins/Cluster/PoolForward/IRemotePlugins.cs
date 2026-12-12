using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

public interface IRemotePlugins
{
    RemotePlugin? Find(Guid instanceId);

    IReadOnlyList<RemotePlugin> All();
}

public sealed record RemotePlugin(Guid InstanceId, string PluginTypeId, string PoolId, bool HttpEndpoints, IReevePlugin Plugin);
