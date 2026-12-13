using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolHostRefusals(
    Func<PluginRegistry> registry,
    IPoolHostRule rule,
    Func<IPoolHostTable> table,
    IClusterGenerations generations) : IPoolHostRefusals
{
    public async Task<PoolHostRefusal?> ForInstanceAsync(Guid instanceId, string? pluginTypeId, CancellationToken cancellationToken)
    {
        var typeId = pluginTypeId ?? CommittedTypeOf(instanceId);
        if (string.IsNullOrEmpty(typeId) || registry().Find(typeId) is not PooledPluginFactory pooled)
        {
            return null;
        }

        return pooled.AssignedPool is { } poolId && rule.Holds(poolId)
            ? await RefuseAsync($"The plugin instance '{instanceId}'", poolId, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<PoolHostRefusal?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        registry().Find(pluginTypeId) is PooledPluginFactory { AssignedPool: { } assignedPool } pooled
            ? await ForPooledTypeAsync(pluginTypeId, assignedPool, cancellationToken).ConfigureAwait(false)
            : null;

    public async Task<PoolHostRefusal?> ForPooledTypeAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        rule.Holds(poolId)
            ? await RefuseAsync($"The plugin type '{pluginTypeId}'", poolId, cancellationToken).ConfigureAwait(false)
            : null;

    public async Task<PoolHostRefusal?> ForAssignmentAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken)
    {
        if (!rule.Holds(poolId))
        {
            return null;
        }

        var hosts = await table().ReadAsync(cancellationToken).ConfigureAwait(false);
        var where = !hosts.Known
            ? "the host of the pool is not known now"
            : hosts.HostOf(poolId) is { } host
                ? $"the pool is hosted by replica '{host.HostReplicaId}'"
                : "no replica hosts the pool now";
        return new PoolHostRefusal(
            $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}' by this replica: {where}. This replica cannot reach it ({PoolHostRefusal.Code}).");
    }

    private string? CommittedTypeOf(Guid instanceId) =>
        generations.Current?.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).KeyState(instanceId).PluginTypeId;

    private async Task<PoolHostRefusal> RefuseAsync(string subject, string poolId, CancellationToken cancellationToken)
    {
        var hosts = await table().ReadAsync(cancellationToken).ConfigureAwait(false);
        var where = !hosts.Known
            ? "whose host is not known now"
            : hosts.HostOf(poolId) is { } host
                ? $"hosted by replica '{host.HostReplicaId}'"
                : "which no replica hosts now";
        return new PoolHostRefusal($"{subject} runs in the pool '{poolId}', {where}. This replica cannot reach it ({PoolHostRefusal.Code}).");
    }
}
