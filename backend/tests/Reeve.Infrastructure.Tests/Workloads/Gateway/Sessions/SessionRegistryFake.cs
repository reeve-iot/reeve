using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;

internal sealed class SessionRegistryFake : IWorkloadSessionRegistry
{
    private readonly Dictionary<Guid, WorkloadSessionInfo> sessions = [];

    public event Action<WorkloadSessionInfo>? LocalSessionOpened { add { } remove { } }

    public event Action<WorkloadSessionInfo>? LocalSessionClosed { add { } remove { } }

    public bool NotKnownYet { get; set; }

    public void Put(WorkloadSessionInfo session) => sessions[session.InstanceId] = session;

    public ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AdapterSessionLocation>(
            NotKnownYet ? new AdapterSessionLocation.NotKnownYet()
            : sessions.ContainsKey(instanceId) ? new AdapterSessionLocation.Here()
            : new AdapterSessionLocation.Nowhere());

    public ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(!NotKnownYet && sessions.ContainsKey(instanceId));

    public ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(NotKnownYet ? null : sessions.GetValueOrDefault(instanceId));

    public ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<WorkloadCommandDispatch> SendCommandAsync(
        Guid instanceId, AdapterCommand command, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public ValueTask<WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(
        Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
