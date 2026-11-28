using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class LoggingWorkloadSessionSink(ILogger<LoggingWorkloadSessionSink> logger) : IWorkloadSessionSink
{
    private readonly ILogger<LoggingWorkloadSessionSink> logger = logger;

    public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default)
    {
        logger.LogDebug(
            "Workload {InstanceId} snapshot: {DeviceCount} devices, {StateCount} states (no-op sink).",
            instanceId, snapshot.Devices.Count, snapshot.States.Count);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken cancellationToken = default)
    {
        logger.LogDebug("Workload {InstanceId} state for {ExternalId} (no-op sink).", instanceId, state.ExternalId);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default)
    {
        logger.LogDebug("Workload {InstanceId} discovered {ExternalId} (no-op sink).", instanceId, discovered.ExternalId);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default)
    {
        logger.LogDebug("Workload {InstanceId} health {Status} (no-op sink).", instanceId, health.Status);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default)
    {
        logger.LogDebug("Workload {InstanceId} command response for {CorrelationId} (no-op sink).", instanceId, response.CorrelationId);
        return ValueTask.CompletedTask;
    }
}
