using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed class WorkloadCommandResponseSink(
    IWorkloadSessionSink inner,
    IWorkloadCommandResponseHandler responseHandler,
    IWorkloadCommandAwaiter commandAwaiter,
    ILogger<WorkloadCommandResponseSink> logger) : IWorkloadSessionSink
{
    public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default)
        => inner.OnSnapshotAsync(instanceId, snapshot, cancellationToken);

    public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken cancellationToken = default)
        => inner.OnDeviceStateAsync(instanceId, state, cancellationToken);

    public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default)
        => inner.OnDiscoveredDeviceAsync(instanceId, discovered, cancellationToken);

    public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default)
        => inner.OnHealthAsync(instanceId, health, cancellationToken);

    public ValueTask OnDataAsync(Guid instanceId, Reeve.Adapters.Protocol.Session.SessionEnvelope envelope, CancellationToken cancellationToken = default)
        => inner.OnDataAsync(instanceId, envelope, cancellationToken);

    public async ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default)
    {
        commandAwaiter.TryComplete(instanceId, response);

        try
        {
            await responseHandler.CompleteCommandFromResponseAsync(instanceId, response, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Completing the durable command row for instance {InstanceId} threw; the response still flows to ingestion.", instanceId);
        }

        await inner.OnCommandResponseAsync(instanceId, response, cancellationToken).ConfigureAwait(false);
    }
}
