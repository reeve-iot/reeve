using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadSessionSink
{
    ValueTask OnSnapshotAsync(AdapterSessionStates session, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default);

    ValueTask OnDeviceStateAsync(AdapterSessionStates session, DeviceStateMessage state, CancellationToken cancellationToken = default);

    ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default);

    ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default);

    ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default);

    ValueTask OnDataAsync(Guid instanceId, Reeve.Adapters.Protocol.Session.SessionEnvelope envelope, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

public sealed record SnapshotPayloadEnvelope(
    IReadOnlyList<DiscoveredDeviceMessage> Devices,
    IReadOnlyList<DeviceStateMessage> States);
