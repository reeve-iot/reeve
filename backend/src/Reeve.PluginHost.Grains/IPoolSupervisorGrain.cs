using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPoolSupervisorGrain")]
public interface IPoolSupervisorGrain : IGrainWithStringKey
{
    [Alias("Ensure")]
    Task<PoolObserved> Ensure(DesiredInstances desired);

    [Alias("Sweep")]
    Task<PoolObserved> Sweep();

    [Alias("ReleaseType")]
    Task ReleaseType(string pluginTypeId);

    [ReadOnly]
    [Alias("Observe")]
    Task<PoolObserved> Observe();

    [ResponseTimeout(Supervision.SupervisorTimings.SpreadCeiling)]
    [Alias("Spread")]
    Task<SpreadAnswer> Spread();

    [ResponseTimeout(Supervision.SupervisorTimings.OperateCeiling)]
    [Alias("Operate")]
    Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation);

    [Alias("Ended")]
    Task Ended(Guid instanceId, long incarnation, Fault fault);

    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("Describe")]
    Task<CallResult> Describe(TypeDescribe request);
}
