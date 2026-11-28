using Reeve.Domain.Workloads;

namespace Reeve.Application.Workloads;

public interface IWorkloadSessionDiagnosticsRecorder
{
    Task RecordAttemptAsync(Guid instanceId, WorkloadSessionAttemptState state, string? detail, CancellationToken cancellationToken, bool tokenVerified = false);

    Task RecordDisconnectAsync(Guid instanceId, WorkloadSessionDisconnectCause cause, string? detail, CancellationToken cancellationToken, bool tokenVerified = false);
}

public interface IWorkloadSessionDiagnosticsReader
{
    Task<WorkloadSessionDiagnostics?> GetAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<WorkloadGatewayStatusAggregate> GetGatewayStatusAsync(CancellationToken cancellationToken);
}

public interface IWorkloadSessionDiagnosticsPruner
{
    Task<int> PruneAsync(CancellationToken cancellationToken);
}

public sealed record WorkloadGatewayStatusAggregate(
    IReadOnlyList<WorkloadHandshakeFailureView> RecentHandshakeFailures,
    int LastSeenConnectedCount,
    int TotalInstancesWithDiagnostics)
{
    public static readonly WorkloadGatewayStatusAggregate Empty = new([], 0, 0);
}

public sealed record WorkloadHandshakeFailureView(
    Guid InstanceId,
    WorkloadSessionAttemptState LastAttemptState,
    string? LastAttemptDetail,
    DateTimeOffset? LastAttemptAtUtc,
    WorkloadSessionDisconnectCause LastDisconnectCause,
    DateTimeOffset? LastDisconnectAtUtc);

public static class WorkloadSessionAttemptStateClassification
{
    public static bool IsHandshakeFailure(this WorkloadSessionAttemptState state) => state switch
    {
        WorkloadSessionAttemptState.Unauthorized401BadToken => true,
        WorkloadSessionAttemptState.InstanceIdMismatch409 => true,
        WorkloadSessionAttemptState.HelloRejected => true,
        WorkloadSessionAttemptState.TlsFailure => true,
        _ => false,
    };
}
