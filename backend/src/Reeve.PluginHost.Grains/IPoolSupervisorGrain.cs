using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPoolSupervisorGrain")]
public interface IPoolSupervisorGrain : IGrainWithStringKey
{
    [Alias("Ensure")]
    Task<PoolObserved> Ensure(DesiredInstances desired);

    [ReadOnly]
    [Alias("Observe")]
    Task<PoolObserved> Observe();

    [ResponseTimeout(Supervision.SupervisorTimings.OperateCeiling)]
    [Alias("Operate")]
    Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation, long generation);
}
