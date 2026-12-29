using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed class WorkloadRegistryMatterBridgeSessionChannel(
    IWorkloadSessionRegistry registry,
    IApplicationWorkloadLocator workloads) : IMatterBridgeSessionChannel
{
    public async ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default)
        => await FindAsync(cancellationToken).ConfigureAwait(false) is { } id
            ? (await registry.GetSessionAsync(id, cancellationToken).ConfigureAwait(false))?.SessionId
            : null;

    public async ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken cancellationToken = default)
        => await FindAsync(cancellationToken).ConfigureAwait(false) is { } id
            && await registry.SendFrameAsync(id, command, cancellationToken).ConfigureAwait(false);

    private ValueTask<Guid?> FindAsync(CancellationToken cancellationToken)
        => workloads.FindAsync(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, cancellationToken);
}
