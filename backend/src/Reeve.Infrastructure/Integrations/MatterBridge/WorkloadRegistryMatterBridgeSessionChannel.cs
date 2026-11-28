using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed class WorkloadRegistryMatterBridgeSessionChannel(IWorkloadSessionRegistry registry)
    : IMatterBridgeSessionChannel
{
    private static readonly Guid BridgeInstanceId = MatterBridgeWellKnownIds.MatterBridge;
    private readonly IWorkloadSessionRegistry registry = registry;

    public async ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default) =>
        (await registry.GetSessionAsync(BridgeInstanceId, cancellationToken).ConfigureAwait(false))?.SessionId;

    public async ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken cancellationToken = default) =>
        await registry.SendFrameAsync(BridgeInstanceId, command, cancellationToken).ConfigureAwait(false);
}
