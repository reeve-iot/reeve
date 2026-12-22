using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed record WorkloadSessionInfo(
    Guid InstanceId,
    Guid SessionId,
    string SpecHash,
    ProtocolRange Protocol,
    string AppVersion,
    string? ApiSchema,
    DateTimeOffset ConnectedAtUtc,
    DateTimeOffset LastActivityUtc,
    DateTimeOffset? TokenExpiresAtUtc = null);

public enum WorkloadCommandDispatch
{
    Delivered = 0,

    NoSession,

    SendFailed
}

public enum WorkloadCommandAwaitStatus
{
    Completed = 0,

    Timeout,

    NoSession,

    SendFailed,
}

public readonly record struct WorkloadCommandAwaitOutcome(
    WorkloadCommandAwaitStatus Status,
    AdapterCommandResponse? Response)
{
    public static readonly WorkloadCommandAwaitOutcome NoSession = new(WorkloadCommandAwaitStatus.NoSession, null);
    public static readonly WorkloadCommandAwaitOutcome SendFailed = new(WorkloadCommandAwaitStatus.SendFailed, null);
    public static readonly WorkloadCommandAwaitOutcome Timeout = new(WorkloadCommandAwaitStatus.Timeout, null);

    public static WorkloadCommandAwaitOutcome Completed(AdapterCommandResponse response) =>
        new(WorkloadCommandAwaitStatus.Completed, response);
}

public interface IWorkloadSessionRegistry
{
    event Action<WorkloadSessionInfo>? LocalSessionOpened;

    event Action<WorkloadSessionInfo>? LocalSessionClosed;

    ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default);

    ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default);

    ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default);

    ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default);

    ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    ValueTask TouchAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc, CancellationToken cancellationToken = default);

    ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default);

    ValueTask<WorkloadCommandDispatch> SendCommandAsync(Guid instanceId, AdapterCommand command, CancellationToken cancellationToken = default);

    ValueTask<WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(
        Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken = default);

    ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default);

    ValueTask<WorkloadSessionLocality> GetLocalityAsync(Guid instanceId, CancellationToken cancellationToken = default);
}

public enum WorkloadSessionLocality
{
    Unknown = 0,

    NoSession,

    Local,

    Remote,
}
