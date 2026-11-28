namespace Reeve.Infrastructure.Cluster;

public sealed record RecoveryRestartRequest(string TargetReplicaId, string Reason);

public enum RecoveryRestartOutcomeKind
{
    LocalRestartScheduled,

    RemoteRestartAcknowledged,

    ReplicaNotRunning,

    TargetRequired,

    TargetUnreachable,

    TargetNoAnswer,

    TargetFailed,
}

public sealed record RecoveryRestartOutcome(RecoveryRestartOutcomeKind Kind, string TargetReplicaId);
