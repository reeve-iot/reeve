using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary><see cref="SafeMode"/> and <see cref="Reason"/> describe only the replica named by
/// <see cref="ReplicaId"/>; <see cref="Replicas"/> is the DB-authoritative fleet view any replica answers alike.</summary>
public sealed record RecoveryStatusResponse(
    bool SafeMode,
    string? Reason,
    int ConsecutiveFailures,
    DateTimeOffset? LastSuccessfulBootUtc,
    DateTimeOffset? LastFailureUtc,
    string? LastFailureReason,
    string ReplicaId,
    int AutoEngageThreshold,
    IReadOnlyList<RecoveryReplicaStatus> Replicas);

/// <summary>One replica's boot row, and <see cref="SafeMode"/> as its running process reports it: null when none runs or none
/// could be read. A booted replica resets its streak, in safe mode too, so the streak cannot say who is in safe mode.</summary>
public sealed record RecoveryReplicaStatus(
    string ReplicaId,
    bool IsCurrent,
    int ConsecutiveFailures,
    bool AtAutoEngageThreshold,
    DateTimeOffset? LastSuccessfulBootUtc,
    DateTimeOffset? LastFailureUtc,
    string? LastFailureReason,
    bool? SafeMode);

/// <summary>The minimum an operator needs to triage a broken plugin: its type, display name and enabled state.</summary>
public sealed record RecoveryPluginRow(
    Guid Id,
    string PluginTypeId,
    string DisplayName,
    bool IsEnabled);

/// <summary>Response of the plugin-toggle endpoint.</summary>
public sealed record RecoveryPluginToggleResponse(Guid Id, bool IsEnabled);

/// <summary>A single log entry from the startup ring buffer.</summary>
public sealed record RecoveryLogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Message,
    string? Exception);

/// <summary><see cref="Confirm"/> must be true or the endpoint 400s. A blank <see cref="ReplicaId"/> means the serving replica on one
/// replica and is a 400 above one; there is deliberately no "all" sentinel, so a malformed value cannot stop the whole fleet.</summary>
public sealed record RestartConfirmRequest(
    bool Confirm,
    [StringLength(200)] string? ReplicaId = null);

/// <summary>Names the replica the restart was actually aimed at, so the UI can never report "restarting" while a
/// different pod goes down.</summary>
public sealed record RecoveryRestartResponse(string TargetReplicaId, bool IsCurrentReplica);

/// <summary>The <c>errorCode</c> a refused recovery restart carries, so a caller can tell the refusals apart.</summary>
public static class RecoveryErrorCodes
{
    /// <summary>400: the body did not carry <c>"confirm": true</c>.</summary>
    public const string RestartConfirmRequired = "RECOVERY_RESTART_CONFIRM_REQUIRED";

    /// <summary>400: no <c>replicaId</c> above one replica, where the serving replica is the balancer's pick.</summary>
    public const string RestartTargetRequired = "RECOVERY_RESTART_TARGET_REQUIRED";

    /// <summary>404: no running replica has that id. It may have stopped or been replaced; read the status again.</summary>
    public const string ReplicaNotRunning = "RECOVERY_REPLICA_NOT_RUNNING";

    /// <summary>503: the replica could not be reached or did not take the request in time. Nothing ran; retry.</summary>
    public const string ReplicaUnreachable = "RECOVERY_REPLICA_UNREACHABLE";

    /// <summary>504: the replica took the request and did not answer in time. It may be restarting; check before retrying.</summary>
    public const string ReplicaNoAnswer = "RECOVERY_REPLICA_NO_ANSWER";

    /// <summary>502: the replica took the request and could not complete it, so it did not stop.</summary>
    public const string ReplicaRestartFailed = "RECOVERY_REPLICA_RESTART_FAILED";
}
