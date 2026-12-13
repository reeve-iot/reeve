using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Flows;

internal sealed class FlowStartPlacementService(
    Func<PluginRegistry> registry,
    IPoolHostRule rule,
    Func<IPoolHostTable> table,
    IClusterGenerations generations,
    ReplicaProcessIdentity process,
    RemotePoolInstances remote,
    IPluginInstanceManager plugins,
    IAlertLookup alerts) : IFlowStartPlacement
{
    private static readonly FlowStartPlacement Here = new FlowStartPlacement.Here();

    private static readonly FlowStartPlacement NoHost = new FlowStartPlacement.NoHost();

    public async Task<FlowStartPlacement> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        if (rule.HeldPoolOf(registry().Find(pluginTypeId)) is not { } poolId)
        {
            return Here;
        }

        var hosts = await table().ReadAsync(cancellationToken).ConfigureAwait(false);
        return hosts.Known && hosts.HostOf(poolId) is { HostProcessId: { } processId } host
            && processId != process.Local.ProcessId && host.HostReplicaId != process.Local.ReplicaId
            ? new FlowStartPlacement.Host(new ReplicaProcess(host.HostReplicaId, processId))
            : NoHost;
    }

    public Task<FlowStartPlacement> ForInstanceTypeAsync(Guid instanceId, CancellationToken cancellationToken) =>
        CommittedPluginTypes.Of(generations, instanceId) is { Length: > 0 } typeId
            ? ForTypeAsync(typeId, cancellationToken)
            : Task.FromResult(Here);

    public Task<FlowStartPlacement> ForRunningInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (CommittedPluginTypes.Of(generations, instanceId) is not { Length: > 0 } typeId
            || !rule.HoldsFor(registry().Find(typeId))
            || (plugins.GetPlugin(instanceId) is { } running && running is not PooledRemotePlugin))
        {
            return Task.FromResult(Here);
        }

        return Task.FromResult(
            remote.EntryOf(instanceId) is { } entry
            && entry.Host.ProcessId != process.Local.ProcessId && entry.Host.ReplicaId != process.Local.ReplicaId
                ? new FlowStartPlacement.Host(entry.Host)
                : NoHost);
    }

    public async Task<FlowStartPlacement> ForRepairAsync(Guid alertId, CancellationToken cancellationToken) =>
        await alerts.FindAsync(alertId, cancellationToken).ConfigureAwait(false) is { PluginInstanceId: { } instanceId }
            ? await ForInstanceTypeAsync(instanceId, cancellationToken).ConfigureAwait(false)
            : Here;
}
