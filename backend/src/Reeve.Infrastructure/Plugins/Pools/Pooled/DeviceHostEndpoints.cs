using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class DeviceHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{
    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var json = PoolPluginJson.Default;

        endpoints.Handle(session, replicaId, HostTargets.DevicesVisible, json.DevicesVisibleRequest, json.DeviceListResponse, request => request.InstanceId, VisibleAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesDetails, json.DevicesDetailsRequest, json.DeviceListResponse, request => request.InstanceId, DetailsAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesGet, json.DevicesGetRequest, json.DeviceResponse, request => request.InstanceId, GetAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesMetadataGet, json.DeviceMetadataGetRequest, json.DeviceMetadataResponse, request => request.InstanceId, MetadataGetAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesMetadataSet, json.DeviceMetadataSetRequest, empty, request => request.InstanceId, MetadataSetAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesMetadataDelete, json.DeviceMetadataDeleteRequest, empty, request => request.InstanceId, MetadataDeleteAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesMetadataAll, json.DeviceMetadataAllRequest, json.DeviceMetadataAllResponse, request => request.InstanceId, MetadataAllAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesCommand, json.DevicesCommandRequest, json.DeviceCommandAnswer, request => request.InstanceId, CommandAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesRawProperties, json.DevicesRawPropertiesRequest, json.DeviceCommandAnswer, request => request.InstanceId, RawPropertiesAsync);
        endpoints.Handle(session, replicaId, HostTargets.DevicesContributeEvent, json.DevicesContributeEventRequest, json.ContributeEventResponse, request => request.InstanceId, ContributeEventAsync);
    }

    private static async Task<DeviceListResponse> VisibleAsync(PooledBinding binding, DevicesVisibleRequest request, CancellationToken cancellationToken)
    {
        var read = HostEndpoints.Facade<IDeviceReadAccess>(binding);
        var devices = request.UserId is { } userId
            ? await read.GetVisibleDevicesForUserAsync(userId, cancellationToken).ConfigureAwait(false)
            : await read.GetVisibleDevicesAsync(cancellationToken).ConfigureAwait(false);
        return new DeviceListResponse(PoolContractJson.ToElement(devices));
    }

    private static async Task<DeviceListResponse> DetailsAsync(PooledBinding binding, DevicesDetailsRequest request, CancellationToken cancellationToken)
    {
        var details = await HostEndpoints.Facade<IDeviceReadAccess>(binding)
            .GetVisibleDevicesForUserAsync(request.UserId, request.DeviceIds, cancellationToken)
            .ConfigureAwait(false);
        return new DeviceListResponse(PoolContractJson.ToElement(details));
    }

    private static async Task<DeviceResponse> GetAsync(PooledBinding binding, DevicesGetRequest request, CancellationToken cancellationToken)
    {
        var device = await HostEndpoints.Facade<IDeviceReadAccess>(binding).GetDeviceAsync(request.DeviceId, cancellationToken).ConfigureAwait(false);
        return new DeviceResponse(device is null ? null : PoolContractJson.ToElement(device));
    }

    private static async Task<DeviceMetadataResponse> MetadataGetAsync(PooledBinding binding, DeviceMetadataGetRequest request, CancellationToken cancellationToken)
    {
        using var metadata = await HostEndpoints.Facade<IDeviceReadAccess>(binding).DeviceMetadata.GetAsync(request.DeviceId, cancellationToken).ConfigureAwait(false);
        return new DeviceMetadataResponse(metadata?.RootElement.Clone());
    }

    private static async Task<PoolEmpty> MetadataSetAsync(PooledBinding binding, DeviceMetadataSetRequest request, CancellationToken cancellationToken)
    {
        using var metadata = request.Metadata is { } element ? JsonDocument.Parse(element.GetRawText()) : null;
        await HostEndpoints.Facade<IDeviceReadAccess>(binding).DeviceMetadata.SetAsync(request.DeviceId, metadata, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<PoolEmpty> MetadataDeleteAsync(PooledBinding binding, DeviceMetadataDeleteRequest request, CancellationToken cancellationToken)
    {
        await HostEndpoints.Facade<IDeviceReadAccess>(binding).DeviceMetadata.DeleteAsync(request.DeviceId, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private static async Task<DeviceMetadataAllResponse> MetadataAllAsync(PooledBinding binding, DeviceMetadataAllRequest request, CancellationToken cancellationToken)
    {
        var all = await HostEndpoints.Facade<IDeviceReadAccess>(binding).DeviceMetadata.GetAllAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return new DeviceMetadataAllResponse(all.ToDictionary(pair => pair.Key, pair => pair.Value?.RootElement.Clone()));
        }
        finally
        {
            foreach (var document in all.Values)
            {
                document?.Dispose();
            }
        }
    }

    private static async Task<DeviceCommandAnswer> CommandAsync(PooledBinding binding, DevicesCommandRequest request, CancellationToken cancellationToken)
    {
        var control = HostEndpoints.Facade<IDeviceControlAccess>(binding);
        var command = PoolContractJson.FromElement<CanonicalDeviceCommandRequest>(request.Request);
        var response = request.UserId is { } userId
            ? await control.SendCanonicalCommandForUserAsync(userId, request.DeviceId, command, cancellationToken).ConfigureAwait(false)
            : await control.SendCanonicalCommandAsync(request.DeviceId, command, cancellationToken).ConfigureAwait(false);
        return new DeviceCommandAnswer(PoolContractJson.ToElement(response));
    }

    private static async Task<DeviceCommandAnswer> RawPropertiesAsync(PooledBinding binding, DevicesRawPropertiesRequest request, CancellationToken cancellationToken)
    {
        var response = await HostEndpoints.Facade<IDeviceControlAccess>(binding)
            .SetRawPropertiesAsync(request.DeviceId, request.Properties, cancellationToken)
            .ConfigureAwait(false);
        return new DeviceCommandAnswer(PoolContractJson.ToElement(response));
    }

    private static async Task<ContributeEventResponse> ContributeEventAsync(PooledBinding binding, DevicesContributeEventRequest request, CancellationToken cancellationToken)
    {
        var accepted = await HostEndpoints.Facade<IDeviceEventContribution>(binding)
            .ContributeEventAsync(request.DeviceId, request.Event, request.ObservedAtUtc, cancellationToken)
            .ConfigureAwait(false);
        return new ContributeEventResponse(accepted);
    }
}
