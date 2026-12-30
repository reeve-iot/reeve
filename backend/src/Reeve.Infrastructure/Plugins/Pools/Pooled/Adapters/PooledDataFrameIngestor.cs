using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;

internal sealed class PooledDataFrameIngestor(IPooledInstance owner) : IAdapterDataFrameIngestor
{
    public async Task IngestAdapterDataFrameAsync(string dataKind, string payloadJson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataKind);
        ArgumentNullException.ThrowIfNull(payloadJson);
        await owner.CallWorkloadFrameAsync(
            AdapterTargets.DataFrame,
            new AdapterDataFrameRequest(owner.InstanceId, dataKind, payloadJson),
            PoolPluginJson.Default.AdapterDataFrameRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
    }
}
