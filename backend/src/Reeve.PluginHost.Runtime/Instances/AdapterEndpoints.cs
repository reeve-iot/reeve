using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class AdapterEndpoints : IPoolInstanceEndpoints
{
    public void Register(IPoolHandlers handlers, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;
        handlers.Handle(
            AdapterTargets.Discovered,
            json.AdapterMessageRequest,
            empty,
            async (request, _, cancellationToken) =>
            {
                var ingestor = instances.ContractOf<IAdapterTelemetryIngestor>(request.InstanceId);
                var message = Read(request.Message, AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage);
                await instances.InvokePluginAsync(request.InstanceId, token => ingestor.IngestDiscoveredDeviceAsync(message, token), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
        handlers.Handle(
            AdapterTargets.State,
            json.AdapterMessageRequest,
            empty,
            async (request, _, cancellationToken) =>
            {
                var ingestor = instances.ContractOf<IAdapterTelemetryIngestor>(request.InstanceId);
                var message = Read(request.Message, AdapterProtocolJsonContext.Default.DeviceStateMessage);
                await instances.InvokePluginAsync(request.InstanceId, token => ingestor.IngestDeviceStateAsync(message, token), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
        handlers.Handle(
            AdapterTargets.DataFrame,
            json.AdapterDataFrameRequest,
            empty,
            async (request, _, cancellationToken) =>
            {
                var ingestor = instances.ContractOf<IAdapterDataFrameIngestor>(request.InstanceId);
                await instances.InvokePluginAsync(request.InstanceId, token => ingestor.IngestAdapterDataFrameAsync(request.DataKind, request.PayloadJson, token), cancellationToken).ConfigureAwait(false);
                return new PoolEmpty();
            });
    }

    private static T Read<T>(JsonElement element, JsonTypeInfo<T> info)
        where T : class
    {
        try
        {
            return element.Deserialize(info) ?? throw Unbound(typeof(T).Name);
        }
        catch (JsonException)
        {
            throw Unbound(typeof(T).Name);
        }
    }

    private static PoolCallException Unbound(string type) =>
        new(PluginCallCodes.PluginArgumentInvalid, $"The adapter message does not bind to {type}.");
}
