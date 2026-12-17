using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class LeaseInstanceEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers session, PoolInstanceHost instances)
    {
        session.Handle(
            LeaseTargets.Lost,
            PoolLeaseJson.Default.LeaseLostNotice,
            PoolProtocolJson.Default.PoolEmpty,
            (notice, _, _) =>
            {
                OwnershipOf(instances, notice.InstanceId)?.Lose(notice.LeaseIds);
                return Task.FromResult(new PoolEmpty());
            });
        session.Ended.Register(() => LoseEverything(instances));
    }

    private static void LoseEverything(PoolInstanceHost instances)
    {
        foreach (var instanceId in instances.InstanceIds)
        {
            OwnershipOf(instances, instanceId)?.LoseAll();
        }
    }

    private static PoolConnectionOwnership? OwnershipOf(PoolInstanceHost instances, Guid instanceId) =>
        instances.HostServicesUnlessGone(instanceId)?.Facades.TryGetCreated<IPluginConnectionOwnership>() as PoolConnectionOwnership;
}
