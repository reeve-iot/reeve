namespace Reeve.Domain.Workloads;

public enum WorkloadSessionAttemptState
{
    None = 0,

    TlsFailure = 1,

    Unauthorized401BadToken = 2,

    InstanceIdMismatch409 = 3,

    ConnectedAwaitingHello = 4,

    HelloRejected = 5,

    SessionLive = 6,

    ReloadDeferred = 7
}

public enum WorkloadSessionDisconnectCause
{
    None = 0,

    ClientClosed = 1,

    HeartbeatTimeout = 2,

    ServerRevokedToken = 3,

    ProtocolError = 4,

    TransportError = 5,

    Superseded = 6,

    DispatchStalled = 7,

    ReplicaNotServing = 8
}

public sealed class WorkloadSessionDiagnostics
{
    public const int MaxDetailLength = 500;

    private WorkloadSessionDiagnostics()
    {
    }

    public static WorkloadSessionDiagnostics Create(Guid instanceId, DateTimeOffset nowUtc)
    {
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("Instance id is required.", nameof(instanceId));
        }

        return new WorkloadSessionDiagnostics
        {
            InstanceId = instanceId,
            LastAttemptState = WorkloadSessionAttemptState.None,
            LastDisconnectCause = WorkloadSessionDisconnectCause.None,
            UpdatedAtUtc = nowUtc
        };
    }

    public Guid InstanceId { get; private set; }

    public WorkloadSessionAttemptState LastAttemptState { get; private set; }

    public DateTimeOffset? LastAttemptAtUtc { get; private set; }

    public string? LastAttemptDetail { get; private set; }

    public WorkloadSessionDisconnectCause LastDisconnectCause { get; private set; }

    public DateTimeOffset? LastDisconnectAtUtc { get; private set; }

    public string? LastDisconnectDetail { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void RecordAttempt(WorkloadSessionAttemptState state, string? detail, DateTimeOffset nowUtc)
    {
        LastAttemptState = state;
        LastAttemptDetail = Truncate(detail);
        LastAttemptAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    public void RecordDisconnect(WorkloadSessionDisconnectCause cause, string? detail, DateTimeOffset nowUtc)
    {
        LastDisconnectCause = cause;
        LastDisconnectDetail = Truncate(detail);
        LastDisconnectAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    private static string? Truncate(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        var trimmed = detail.Trim();
        return trimmed.Length > MaxDetailLength ? trimmed[..MaxDetailLength] : trimmed;
    }
}
