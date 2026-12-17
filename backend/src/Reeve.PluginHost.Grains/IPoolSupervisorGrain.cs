using Orleans;

namespace Reeve.PluginHost.Grains;

public interface IPoolSupervisorGrain : IGrainWithStringKey
{
    Task<PoolObserved> Ensure(DesiredInstances desired);

    Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation);
}
