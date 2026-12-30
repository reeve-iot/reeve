using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class MatterBridgeSessionSink(
    IWorkloadSessionSink inner,
    IMatterBridgeSessionInbound bridgeInbound,
    IApplicationWorkloadLocator workloads,
    ILogger<MatterBridgeSessionSink> logger) : IWorkloadSessionSink
{
    private readonly IWorkloadSessionSink inner = inner;
    private readonly IMatterBridgeSessionInbound bridgeInbound = bridgeInbound;
    private readonly ILogger<MatterBridgeSessionSink> logger = logger;

    private ValueTask<bool> IsBridgeAsync(Guid instanceId, CancellationToken cancellationToken)
        => workloads.IsCurrentAsync(
            instanceId, MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, cancellationToken);

    public async ValueTask OnSnapshotAsync(AdapterSessionStates session, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default)
    {
        if (!await IsBridgeAsync(session.WorkloadInstanceId, cancellationToken).ConfigureAwait(false))
        {
            await inner.OnSnapshotAsync(session, snapshot, cancellationToken).ConfigureAwait(false);
            return;
        }

        bridgeInbound.OnBridgeSessionOpened();
    }

    public ValueTask OnDeviceStateAsync(AdapterSessionStates session, DeviceStateMessage state, CancellationToken cancellationToken = default)
        => inner.OnDeviceStateAsync(session, state, cancellationToken);

    public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default)
        => inner.OnDiscoveredDeviceAsync(instanceId, discovered, cancellationToken);

    public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default)
        => inner.OnHealthAsync(instanceId, health, cancellationToken);

    public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default)
        => inner.OnCommandResponseAsync(instanceId, response, cancellationToken);

    public async ValueTask OnDataAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (await IsBridgeAsync(instanceId, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await bridgeInbound.IngestDataAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Matter bridge session sink threw ingesting a {DataKind} DATA frame; dropping it.", envelope.DataKind);
            }
            return;
        }

        await inner.OnDataAsync(instanceId, envelope, cancellationToken).ConfigureAwait(false);
    }
}
