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
        SendAsync(DeviceEventRequest.Create(instanceId, DeviceEventRequest.Discovered, device.SourceId, device: device), cancellationToken);

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
        SendAsync(DeviceEventRequest.Create(instanceId, DeviceEventRequest.Removed, deviceSourceId), cancellationToken);

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
        SendAsync(DeviceEventRequest.Create(instanceId, DeviceEventRequest.RawState, deviceSourceId, stateJson: stateJson), cancellationToken);

    public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) =>
        calls.OrderedAsync(
            BaselineTargets.DeviceEvent,
            () => DeviceEventRequest.Create(instanceId, DeviceEventRequest.State, deviceSourceId, canonicalState: PoolCanonicalStates.ToWire(state), rawPayload: rawVendorPayload),
            PoolPluginJson.Default.DeviceEventRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);

    public Task DeviceCapabilitiesChangedAsync(string deviceSourceId, CapabilityAvailabilityDescriptor descriptor, CancellationToken cancellationToken) =>
        SendAsync(DeviceEventRequest.Create(instanceId, DeviceEventRequest.Capabilities, deviceSourceId, descriptor: descriptor), cancellationToken);

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
        SendAsync(DeviceEventRequest.Create(instanceId, DeviceEventRequest.Availability, deviceSourceId, online: online), cancellationToken);

    public Task DeviceEventOccurredAsync(string deviceSourceId, DeviceEventOccurredEvent @event, string? rawPayload = null, DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default) =>
        SendAsync(
            DeviceEventRequest.Create(instanceId, DeviceEventRequest.Occurred, deviceSourceId, @event: @event, rawPayload: rawPayload, observedAtUtc: observedAtUtc),
            cancellationToken);

    private Task<PoolEmpty> SendAsync(DeviceEventRequest request, CancellationToken cancellationToken) =>
        calls.OrderedAsync(
            BaselineTargets.DeviceEvent,
            request,
            PoolPluginJson.Default.DeviceEventRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
}
