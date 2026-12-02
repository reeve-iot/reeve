using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceMetadata(Guid instanceId, HostCalls calls) : IPluginDeviceMetadata
{
    public async Task<JsonDocument?> GetAsync(Guid logicalDeviceId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.DevicesMetadataGet,
            new DeviceMetadataGetRequest(instanceId, logicalDeviceId),
            PoolPluginJson.Default.DeviceMetadataGetRequest,
            PoolPluginJson.Default.DeviceMetadataResponse,
            ct).ConfigureAwait(false);
        return Own(answer.Metadata);
    }

    public Task SetAsync(Guid logicalDeviceId, JsonDocument? metadata, CancellationToken ct) =>
        calls.CallAsync(
            HostTargets.DevicesMetadataSet,
            new DeviceMetadataSetRequest(instanceId, logicalDeviceId, metadata?.RootElement.Clone()),
            PoolPluginJson.Default.DeviceMetadataSetRequest,
            PoolProtocolJson.Default.PoolEmpty,
            ct);

    public Task DeleteAsync(Guid logicalDeviceId, CancellationToken ct) =>
        calls.CallAsync(
            HostTargets.DevicesMetadataDelete,
            new DeviceMetadataDeleteRequest(instanceId, logicalDeviceId),
            PoolPluginJson.Default.DeviceMetadataDeleteRequest,
            PoolProtocolJson.Default.PoolEmpty,
            ct);

    public async Task<IReadOnlyDictionary<Guid, JsonDocument?>> GetAllAsync(CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.DevicesMetadataAll,
            new DeviceMetadataAllRequest(instanceId),
            PoolPluginJson.Default.DeviceMetadataAllRequest,
            PoolPluginJson.Default.DeviceMetadataAllResponse,
            ct).ConfigureAwait(false);
        return answer.Metadata.ToDictionary(pair => pair.Key, pair => Own(pair.Value));
    }

    private static JsonDocument? Own(JsonElement? element) =>
        element is { } value ? JsonDocument.Parse(value.GetRawText()) : null;
}
