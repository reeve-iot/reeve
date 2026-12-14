using Reeve.Infrastructure.Devices;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledSourceRemovalHandler(IPooledInstance owner) : IDeviceSourceRemovalHandler, IAsyncSourceRemovalDescriber
{
    public string? DescribeSourceRemoval(string sourceId) => null;

    public async Task<string?> DescribeAsync(string sourceId, CancellationToken cancellationToken)
    {
        var answer = await owner.CallAsync(
            RemovalTargets.Describe,
            new RemovalDescribeRequest(owner.InstanceId, sourceId),
            PoolPluginJson.Default.RemovalDescribeRequest,
            PoolPluginJson.Default.RemovalNotice,
            PooledDeadlines.Over(SourceRemovalNotifier.DescribeBound),
            cancellationToken).ConfigureAwait(false);
        return answer.Text;
    }

    public async Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken) =>
        await owner.CallAsync(
            RemovalTargets.Removed,
            new SourcesRemovedRequest(owner.InstanceId, notice.RemovedSourceIds, [.. notice.RemainingSourceIds], notice.ActorUserId),
            PoolPluginJson.Default.SourcesRemovedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PooledDeadlines.Over(SourceRemovalNotifier.DeliveryBound),
            cancellationToken).ConfigureAwait(false);
}
