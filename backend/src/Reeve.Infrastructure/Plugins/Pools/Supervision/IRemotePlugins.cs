using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public interface IRemotePlugins
{
    RemotePlugin? Find(Guid instanceId);

    IReadOnlyList<RemotePlugin> All();
}

public sealed record RemotePlugin(Guid InstanceId, string PluginTypeId, string PoolId, bool HttpEndpoints, IReevePlugin Plugin);
