using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public interface IPooledInstances
{
    bool Owns(Guid instanceId);

    bool IsRunning(Guid instanceId);

    string? PoolOf(Guid instanceId);

    bool ServesLiveType(string pluginTypeId);

    void Ensure();

    void ResetBackoffs();

    PluginHealthReport? HealthOf(Guid instanceId);

    Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken);

    Task<PooledStart> WhenStartedAsync(Guid instanceId, TimeSpan deadline, CancellationToken cancellationToken);

    IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running();
}

internal sealed class PooledInstances(IClusterGenerations generations, PluginRegistry registry, PooledProxies proxies, PoolEnsureSignal signal, PoolBackoffResets resets, IPoolOperations operations, Func<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster> clients, TimeProvider clock) : IPooledInstances
{
    public bool Owns(Guid instanceId) =>
        generations.Current is { } generation
        && generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows.TryGetValue(instanceId, out var row)
        && IsPooledType(generation, row.PluginTypeId);

    public bool IsRunning(Guid instanceId) => proxies.IsRunning(instanceId);

    public string? PoolOf(Guid instanceId) => proxies.PoolOf(instanceId);

    public bool ServesLiveType(string pluginTypeId) =>
        generations.Current is { } generation
        && generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).TryPoolOf(pluginTypeId) is { } poolId
        && clients().Connected().Any(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal));

    public PluginHealthReport? HealthOf(Guid instanceId) => proxies.HealthOf(instanceId);

    public IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running() => proxies.Running();

    public Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken) =>
        operations.OperateAsync(instanceId, kind, cancellationToken);

    public async Task<PooledStart> WhenStartedAsync(Guid instanceId, TimeSpan deadline, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return await proxies.WhenStartedAsync(instanceId, generations.Current?.Head ?? 0, bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new PooledStart.Unconfirmed();
        }
    }

    public void Ensure() => signal.Notify();

    public void ResetBackoffs()
    {
        resets.Request();
        signal.Notify();
    }

    private bool IsPooledType(IGeneration generation, string pluginTypeId) =>
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).TryPoolOf(pluginTypeId) is not null
        || registry.FindRegistered(pluginTypeId)?.Factory is PooledPluginFactory;
}
