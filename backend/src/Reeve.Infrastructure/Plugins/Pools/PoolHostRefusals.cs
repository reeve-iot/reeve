using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolHostRefusals(
    IPoolHostRule rule,
    Func<IPoolHostTable> table,
    IClusterGenerations generations,
    ReplicaProcessIdentity process) : IPoolHostRefusals
{
    public async Task<PoolHostRefusal?> ForInstanceAsync(Guid instanceId, string? pluginTypeId, CancellationToken cancellationToken)
    {
        var typeId = pluginTypeId ?? CommittedTypeOf(instanceId);
        return string.IsNullOrEmpty(typeId) || rule.HeldPoolOf(typeId) is not { } poolId
            ? null
            : await RefuseAsync($"The plugin instance '{instanceId}'", poolId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PoolHostRefusal?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        rule.HeldPoolOf(pluginTypeId) is { } poolId
            ? await ForPooledTypeAsync(pluginTypeId, poolId, cancellationToken).ConfigureAwait(false)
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
        return AssignmentRefusal(pluginTypeId, poolId, hosts);
    }

    public static PoolHostRefusal AssignmentRefusal(string pluginTypeId, string poolId, PoolHosts hosts)
    {
        var cannotAssign = $"The plugin type '{pluginTypeId}' cannot be assigned to the pool '{poolId}'";
        if (!hosts.Known)
        {
            return new PoolHostRefusal(
                $"{cannotAssign}: whether the pool is connected cannot be told now. Try again shortly ({PoolHostRefusal.Code}).");
        }

        return hosts.HostOf(poolId) is { } host
            ? new PoolHostRefusal(
                $"{cannotAssign} by this replica: the pool is hosted by replica '{host.HostReplicaId}'. This replica cannot reach it ({PoolHostRefusal.Code}).")
            : new PoolHostRefusal(
                $"{cannotAssign}: no replica reports the pool now. Check that the pool's host is running with its token, start it if it is not, then try again ({PoolHostRefusal.Code}).");
    }

    private string? CommittedTypeOf(Guid instanceId) => CommittedPluginTypes.Of(generations, instanceId);

    private async Task<PoolHostRefusal> RefuseAsync(string subject, string poolId, CancellationToken cancellationToken)
    {
        var hosts = await table().ReadAsync(cancellationToken).ConfigureAwait(false);
        var where = !hosts.Known
            ? "whose host is not known now"
            : hosts.HostOf(poolId) is { } host
                ? $"hosted by replica '{host.HostReplicaId}'"
                : "which no replica hosts now";
        var namesOtherHost = hosts.Known && hosts.HostOf(poolId) is { HostProcessId: { } processId } && processId != process.Local.ProcessId;
        return new PoolHostRefusal($"{subject} runs in the pool '{poolId}', {where}. This replica cannot reach it ({PoolHostRefusal.Code}).", namesOtherHost);
    }
}
