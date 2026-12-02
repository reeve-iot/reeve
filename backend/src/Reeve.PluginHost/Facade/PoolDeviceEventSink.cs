using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceEventSink(Guid instanceId, HostCalls calls) : IDeviceEventSink
{
    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
        SendAsync(new DeviceEventRequest(instanceId, DeviceEventRequest.Discovered, device.SourceId) { Device = device }, cancellationToken);

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
        SendAsync(new DeviceEventRequest(instanceId, DeviceEventRequest.Removed, deviceSourceId), cancellationToken);

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
        SendAsync(new DeviceEventRequest(instanceId, DeviceEventRequest.RawState, deviceSourceId) { StateJson = stateJson }, cancellationToken);

    public async Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        PoolCanonicalState wire;
        try
        {
            wire = PoolCanonicalStates.ToWire(state);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, HostTargets.DeviceEvent);
        }

        await SendAsync(
            new DeviceEventRequest(instanceId, DeviceEventRequest.State, deviceSourceId)
            {
                CanonicalState = wire,
                RawPayload = rawVendorPayload,
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task DeviceCapabilitiesChangedAsync(string deviceSourceId, CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken) =>
        SendAsync(new DeviceEventRequest(instanceId, DeviceEventRequest.Capabilities, deviceSourceId) { Descriptor = descriptor }, cancellationToken);

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
        SendAsync(new DeviceEventRequest(instanceId, DeviceEventRequest.Availability, deviceSourceId) { Online = online }, cancellationToken);

    public Task DeviceEventOccurredAsync(string deviceSourceId, DeviceEventOccurredEvent @event, string? rawPayload = null, DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default) =>
        SendAsync(
            new DeviceEventRequest(instanceId, DeviceEventRequest.Occurred, deviceSourceId)
            {
                Event = @event,
                RawPayload = rawPayload,
                ObservedAtUtc = observedAtUtc,
            },
            cancellationToken);

    private Task SendAsync(DeviceEventRequest request, CancellationToken cancellationToken) =>
        calls.OrderedAsync(
            HostTargets.DeviceEvent,
            request,
            PoolPluginJson.Default.DeviceEventRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
}
