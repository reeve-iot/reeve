using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;

internal sealed class PooledTelemetryIngestor(IPooledInstance owner) : IAdapterTelemetryIngestor
{
    public async Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await owner.CallWorkloadFrameAsync(
            AdapterTargets.Discovered,
            Request(JsonSerializer.SerializeToElement(message, AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage)),
            PoolPluginJson.Default.AdapterMessageRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await owner.CallWorkloadFrameOfThisIncarnationAsync(
            AdapterTargets.State,
            Request(JsonSerializer.SerializeToElement(message, AdapterProtocolJsonContext.Default.DeviceStateMessage)),
            PoolPluginJson.Default.AdapterMessageRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
    }

    private AdapterMessageRequest Request(JsonElement message) => new(owner.InstanceId, message);
}
