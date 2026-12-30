using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed partial class LoggingWorkloadSessionSink(ILogger<LoggingWorkloadSessionSink> logger) : IWorkloadSessionSink
{
    private readonly ILogger<LoggingWorkloadSessionSink> logger = logger;

    public ValueTask OnSnapshotAsync(AdapterSessionStates session, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default)
    {
        LogSnapshot(logger, session.WorkloadInstanceId, snapshot.Devices.Count, snapshot.States.Count);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnDeviceStateAsync(AdapterSessionStates session, DeviceStateMessage state, CancellationToken cancellationToken = default)
    {
        LogState(logger, session.WorkloadInstanceId, state.ExternalId);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default)
    {
        LogDiscovered(logger, instanceId, discovered.ExternalId);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default)
    {
        LogHealth(logger, instanceId, health.Status);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default)
    {
        LogCommandResponse(logger, instanceId, response.CorrelationId);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} snapshot: {DeviceCount} devices, {StateCount} states (no-op sink).")]
    private static partial void LogSnapshot(ILogger logger, Guid instanceId, int deviceCount, int stateCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} state for {ExternalId} (no-op sink).")]
    private static partial void LogState(ILogger logger, Guid instanceId, string externalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} discovered {ExternalId} (no-op sink).")]
    private static partial void LogDiscovered(ILogger logger, Guid instanceId, string externalId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} health {Status} (no-op sink).")]
    private static partial void LogHealth(ILogger logger, Guid instanceId, AdapterStatus status);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Workload {InstanceId} command response for {CorrelationId} (no-op sink).")]
    private static partial void LogCommandResponse(ILogger logger, Guid instanceId, Guid correlationId);
}
