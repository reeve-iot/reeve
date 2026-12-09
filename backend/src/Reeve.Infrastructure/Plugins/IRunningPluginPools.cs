namespace Reeve.Infrastructure.Plugins;

internal readonly record struct MisplacedInstance(Guid InstanceId, string PluginTypeId, string PoolId, string AssignedPoolId);

internal interface IRunningPluginPools
{
    IReadOnlyList<MisplacedInstance> Misplaced();

    IReadOnlyDictionary<Guid, string> RunningPools();

    bool TryRequestReloadForPool(Guid instanceId, string assignedPoolId, out Task<PluginInstanceManager.LaneAnswer> completion);
}
