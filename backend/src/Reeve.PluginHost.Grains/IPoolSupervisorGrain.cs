using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.IPoolSupervisorGrain")]
public interface IPoolSupervisorGrain : IGrainWithStringKey
{
    [Alias("Ensure")]
    Task<PoolObserved> Ensure(DesiredInstances desired);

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
    Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation, long generation);

    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("Describe")]
    Task<CallResult> Describe(TypeDescribe request);
}
