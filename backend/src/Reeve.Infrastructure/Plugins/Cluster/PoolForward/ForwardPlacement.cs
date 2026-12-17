using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class ForwardPlacement
{
    public static bool RunsHere(IPluginInstanceManager plugins, PoolForwardRequest request) =>
        plugins.GetPluginIncarnation(request.InstanceId) is { Plugin: not Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance } running && running.Number == request.Incarnation;

    public static bool BoundHere(IPluginInstanceManager plugins, PoolForwardRequest request) =>
        plugins.GetPluginIncarnation(request.InstanceId) is { Plugin: IPooledInstance pooled }
        && pooled.BoundReplica == new PoolReplicaId(request.PoolReplicaId);

    public static bool Admits(IPluginInstanceManager plugins, PoolForwardRequest request) =>
        plugins.GetPlugin(request.InstanceId) is not null
        && (!PoolForwardTargets.NeedsHttpEndpointGrant(request.Target)
            || plugins.IsPermissionGranted(request.InstanceId, PluginPermissions.HttpEndpoints));
}
