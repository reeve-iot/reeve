using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledInstanceRemovalHandler(IPooledInstance owner) : IInstanceRemovalHandler, IAsyncInstanceRemovalDescriber
{
    public async Task<string?> DescribeAsync(CancellationToken cancellationToken)
    {
        var answer = await owner.CallAsync(
            InstanceRemovalTargets.Describe,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.RemovalNotice,
            PooledDeadlines.Over(InstanceRemovalNotifier.DescribeBound),
            cancellationToken).ConfigureAwait(false);
        return answer.Text;
    }

    public async Task OnInstanceRemovingAsync(CancellationToken cancellationToken) =>
        await owner.CallAsync(
            InstanceRemovalTargets.Removing,
            new InstanceRef(owner.InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolProtocolJson.Default.PoolEmpty,
            PooledDeadlines.Over(InstanceRemovalNotifier.DeliveryBound),
            cancellationToken).ConfigureAwait(false);
}
