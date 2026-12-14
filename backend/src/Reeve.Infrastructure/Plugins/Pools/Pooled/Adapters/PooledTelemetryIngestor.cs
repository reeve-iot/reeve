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
        await IngestAsync(AdapterTargets.Discovered, JsonSerializer.SerializeToElement(message, AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage), cancellationToken).ConfigureAwait(false);
    }

    public async Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        await IngestAsync(AdapterTargets.State, JsonSerializer.SerializeToElement(message, AdapterProtocolJsonContext.Default.DeviceStateMessage), cancellationToken).ConfigureAwait(false);
    }

    private async Task IngestAsync(string target, JsonElement message, CancellationToken cancellationToken) =>
        await owner.CallAsync(
            target,
            new AdapterMessageRequest(owner.InstanceId, message),
            PoolPluginJson.Default.AdapterMessageRequest,
            PoolProtocolJson.Default.PoolEmpty,
            PoolDeadlines.Call,
            cancellationToken).ConfigureAwait(false);
}
