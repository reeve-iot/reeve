using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;

internal sealed class PooledTelemetryIngestor(PooledPlugin owner) : IAdapterTelemetryIngestor
{
    public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return IngestAsync(AdapterTargets.Discovered, JsonSerializer.SerializeToElement(message, AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage), cancellationToken);
    }

    public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return IngestAsync(AdapterTargets.State, JsonSerializer.SerializeToElement(message, AdapterProtocolJsonContext.Default.DeviceStateMessage), cancellationToken);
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
