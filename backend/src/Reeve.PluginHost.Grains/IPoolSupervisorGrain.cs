using Orleans;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPoolSupervisorGrain")]
public interface IPoolSupervisorGrain : IGrainWithStringKey
{
    [Alias("Ensure")]
    Task<PoolObserved> Ensure(DesiredInstances desired);

    [ResponseTimeout(Supervision.SupervisorTimings.OperateCeiling)]
    [Alias("Operate")]
    Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation, long generation);
}
