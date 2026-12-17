using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public interface IPooledInstances
{
    bool Owns(Guid instanceId);

    bool IsRunning(Guid instanceId);

    void Ensure();

    void ResetBackoffs();

    PluginHealthReport? HealthOf(Guid instanceId);

    IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running();
}

internal sealed class PooledInstances(IClusterGenerations generations, PluginRegistry registry, PooledProxies proxies, PoolEnsureSignal signal, PoolBackoffResets resets) : IPooledInstances
{
    public bool Owns(Guid instanceId) =>
        generations.Current is { } generation
        && generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Rows.TryGetValue(instanceId, out var row)
        && IsPooledType(generation, row.PluginTypeId);

    public bool IsRunning(Guid instanceId) => proxies.IsRunning(instanceId);

    public PluginHealthReport? HealthOf(Guid instanceId) => proxies.HealthOf(instanceId);

    public IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running() => proxies.Running();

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
