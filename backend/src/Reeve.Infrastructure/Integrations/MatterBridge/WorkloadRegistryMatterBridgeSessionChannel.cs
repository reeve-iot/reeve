using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal sealed class WorkloadRegistryMatterBridgeSessionChannel(
    IWorkloadSessionRegistry registry,
    IApplicationWorkloadLocator workloads) : IMatterBridgeSessionChannel
{
    public async ValueTask<Guid?> GetBridgeSessionIdAsync(CancellationToken cancellationToken = default)
    {
        var known = Known();
        if (known is { } id && await registry.GetSessionAsync(id, cancellationToken).ConfigureAwait(false) is { } session)
        {
            return session.SessionId;
        }

        return await FindAsync(cancellationToken).ConfigureAwait(false) is { } found && found != known
            ? (await registry.GetSessionAsync(found, cancellationToken).ConfigureAwait(false))?.SessionId
            : null;
    }

    public async ValueTask<bool> SendCommandAsync(SessionEnvelope command, CancellationToken cancellationToken = default)
    {
        var known = Known();
        if (known is { } id && await registry.SendFrameAsync(id, command, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        return await FindAsync(cancellationToken).ConfigureAwait(false) is { } found
            && found != known
            && await registry.SendFrameAsync(found, command, cancellationToken).ConfigureAwait(false);
    }

    private Guid? Known()
        => workloads.Known(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId);

    private ValueTask<Guid?> FindAsync(CancellationToken cancellationToken)
        => workloads.FindAsync(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, cancellationToken);
}
