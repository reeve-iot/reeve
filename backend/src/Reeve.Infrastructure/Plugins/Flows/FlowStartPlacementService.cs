using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Flows;

internal sealed class FlowStartPlacementService(
    IPoolHostRule rule,
    IClusterGenerations generations,
    IPluginInstanceManager plugins,
    IAlertLookup alerts) : IFlowStartPlacement
{
    private static readonly FlowStartPlacement Here = new FlowStartPlacement.Here();

    public Task<FlowStartPlacement> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        Task.FromResult(OfType(pluginTypeId));

    public Task<FlowStartPlacement> ForInstanceTypeAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Task.FromResult(CommittedPluginTypes.Of(generations, instanceId) is { Length: > 0 } typeId ? OfType(typeId) : Here);

    public Task<FlowStartPlacement> ForRunningInstanceAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Task.FromResult(
            CommittedPluginTypes.Of(generations, instanceId) is not { Length: > 0 } typeId
            || (plugins.GetPlugin(instanceId) is { } running && running is not PooledRemotePlugin)
                ? Here
                : OfType(typeId));

    public async Task<FlowStartPlacement> ForRepairAsync(Guid alertId, CancellationToken cancellationToken) =>
        await alerts.FindAsync(alertId, cancellationToken).ConfigureAwait(false) is { PluginInstanceId: { } instanceId }
            ? await ForInstanceTypeAsync(instanceId, cancellationToken).ConfigureAwait(false)
            : Here;

    private FlowStartPlacement OfType(string pluginTypeId) =>
        rule.HeldPoolOf(pluginTypeId) is { } poolId ? new FlowStartPlacement.PoolHost(poolId) : Here;
}
