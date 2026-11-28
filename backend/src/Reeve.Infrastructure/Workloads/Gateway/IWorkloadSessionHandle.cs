using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Workloads;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadSessionHandle
{
    Guid InstanceId { get; }

    Guid SessionId { get; }

    WorkloadSessionInfo Info { get; }

    CancellationToken ClosingToken { get; }

    ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default);

    ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default);

    ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default);

    ValueTask CloseAsync(string reason, WorkloadSessionDisconnectCause? cause, CancellationToken cancellationToken) =>
        CloseAsync(reason, cancellationToken);
}
