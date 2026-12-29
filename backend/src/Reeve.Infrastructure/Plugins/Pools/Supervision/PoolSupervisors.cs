using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public interface IPoolSupervisors
{
    Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken);

    Task<PoolObserved> SweepAsync(ConnectedPool pool, CancellationToken cancellationToken);

    Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken);

    Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, CancellationToken cancellationToken);

    Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken);
}

internal sealed class ClusterPoolSupervisors : IPoolSupervisors
{
    public Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken) =>
        pool.Client.GetGrain<IPoolSupervisorGrain>(pool.PoolId).Ensure(desired).WaitAsync(cancellationToken);

    public Task<PoolObserved> SweepAsync(ConnectedPool pool, CancellationToken cancellationToken) =>
        pool.Client.GetGrain<IPoolSupervisorGrain>(pool.PoolId).Sweep().WaitAsync(cancellationToken);

    public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken) =>
        pool.Client.GetGrain<IPoolSupervisorGrain>(pool.PoolId).Observe().WaitAsync(cancellationToken);

    public Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, CancellationToken cancellationToken) =>
        pool.Client.GetGrain<IPoolSupervisorGrain>(pool.PoolId).Operate(instanceId, operation).WaitAsync(cancellationToken);

    public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) =>
        pool.Client.GetGrain<IPoolSupervisorGrain>(pool.PoolId).Spread().WaitAsync(cancellationToken);
}
