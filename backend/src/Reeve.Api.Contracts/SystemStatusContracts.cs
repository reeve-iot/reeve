using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>Permission-filtered summaries for the operator's system status page.</summary>
public sealed record SystemStatusResponse(
    string StatusLine,
    string Version,
    string SdkVersion,
    IReadOnlyList<string> Incomplete,
    IReadOnlyList<SystemStatusBox> Boxes)
{
    /// <summary>The keys of the features whose configuration comes from the deployment. Left out when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ManagedFeatures { get; init; }

    /// <summary>The capability switches in force, read when the host starts. Sent to a viewer of the cluster box when the
    /// deployment declared them at the start or <see cref="CapabilitiesAfterRestart"/> is sent; left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SystemCapabilities? Capabilities { get; init; }

    /// <summary>The capability switches as the deployment declares them now, when they differ from <see cref="Capabilities"/>: they
    /// apply when this replica next starts. Left out when the declaration agrees with the switches in force.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SystemCapabilities? CapabilitiesAfterRestart { get; init; }

    /// <summary>The latest managed configuration this replica refused and is still running without; left out when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SystemConfigurationError? ConfigurationError { get; init; }

    /// <summary>The features whose declared configuration is applied as a versioned snapshot: what each replica declares, which version is active, why a declaration waits, whether its effects fail and whether it was released. Left out when no feature is declared that way.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SystemAppliedSnapshot>? AppliedSnapshots { get; init; }
}

/// <summary>The active version of a declared configuration: its number, the SHA-256 of its canonical form and when it was activated.</summary>
public sealed record SystemAppliedSnapshotActive(int Version, string Sha, DateTimeOffset ActivatedAtUtc);

/// <summary>What one replica declares for a feature. <c>Error</c> is why the replica cannot use its declaration, null when it can, and null for a replica that declares nothing for a feature released from management.</summary>
public sealed record SystemAppliedSnapshotReplica(string ReplicaId, string? DeclaredSha, string? Error);

/// <summary>A declaration of the fleet that is not the active version and is refused: its SHA, the machine code and the reason of the refusal and since when it has been refused.</summary>
public sealed record SystemAppliedSnapshotPending(string Sha, string Code, string Reason, DateTimeOffset SinceUtc);

/// <summary>The activation effects of the active version have not completed: the last error and since when they have been failing.</summary>
public sealed record SystemAppliedSnapshotEffects(string Error, DateTimeOffset FailingSinceUtc);

/// <summary>The replica that stopped declaring the feature and released it, and when.</summary>
public sealed record SystemAppliedSnapshotReleased(string ReplicaId, DateTimeOffset AtUtc);

/// <summary>A feature applied as a snapshot. <c>DeclaredSha</c> is the declaration most replicas report, whichever replica answers; <c>Pending</c>, <c>Effects</c> and <c>Released</c> are independent states, each left out when it does not hold.</summary>
public sealed record SystemAppliedSnapshot(
    string Feature,
    string? DeclaredSha,
    SystemAppliedSnapshotActive? Active,
    SystemAppliedSnapshotPending? Pending,
    SystemAppliedSnapshotEffects? Effects,
    SystemAppliedSnapshotReleased? Released,
    IReadOnlyList<SystemAppliedSnapshotReplica> Replicas);

/// <summary>The capability switches of the deployment (<c>Managed:Capabilities</c>), read when the host starts: one member per switch,
/// <c>true</c> when the switch is on. A client that does not find a member treats that switch as on.</summary>
public sealed record SystemCapabilities
{
    /// <summary>False means the C# script block is not registered on this replica.</summary>
    public bool CSharpScripting { get; init; } = true;

    /// <summary>False means a user cannot install, update or uninstall a plugin type, nor create, delete or enable an instance, change type permissions, auto-update choices or workload update decisions.</summary>
    public bool PluginInstall { get; init; } = true;

    /// <summary>False means a user cannot consent to a workload spec that widens beyond the baseline, force-adopt a workload or run device discovery.</summary>
    public bool PrivilegedInstall { get; init; } = true;

    /// <summary>False means a user cannot add, edit, remove or sync a repository that does not come from a resource index, set or clear a repository signing key, or write a repository credential.</summary>
    public bool CustomRepositories { get; init; } = true;

    /// <summary>False means a user cannot change a workload's resources, volume size or parameters, relocate it, purge an orphan or retained volume, switch it to manual, set observe-only, approve secret references, rotate or revoke its tokens, or pause reconciliation.</summary>
    public bool WorkloadOperations { get; init; } = true;

    /// <summary>False means a user cannot restart a replica (the Restart button of the system Cluster tab), switch the object storage backend or purge the old backend.</summary>
    public bool HostOperations { get; init; } = true;

    /// <summary>False means a signed-in user cannot change the password, enrol or remove two-factor methods or passkeys, regenerate backup codes or sign out every session.</summary>
    public bool AccountSelfService { get; init; } = true;

    /// <summary>False means a user cannot create personal access tokens; listing and revoking stay open.</summary>
    public bool PersonalAccessTokens { get; init; } = true;

    /// <summary>False means an administrator cannot change users, roles, role assignments, external identity links or access grants, or clear a user's credentials, two-factor methods or tokens; lists and details stay open.</summary>
    public bool UserManagement { get; init; } = true;

    /// <summary>False means a user cannot reveal a stored secret value or browse a secret provider; binding a reference and the masked listings stay.</summary>
    public bool SecretReveal { get; init; } = true;

    /// <summary>False means a user cannot read the host log; the audit log and workload logs stay.</summary>
    public bool DiagnosticLogs { get; init; } = true;
}

/// <summary>A managed feature whose changed configuration was refused (no part of the change is applied and the last valid configuration stays in force), or a rule of it that is held back (<c>oidc-local-login</c>: the declared section is in force and only <c>DisableLocalLogin</c> is not applied).</summary>
public sealed record SystemConfigurationError(string Feature, string Reason, DateTimeOffset AtUtc);

/// <summary>A visible status box. Details are box-specific and omitted when the box has no detail.</summary>
public sealed record SystemStatusBox(string Id, string State, string Fact, object? Detail = null)
{
    /// <summary>The alerts that need attention in the automations, devices and egress boxes, at most ten; those boxes leave
    /// <see cref="Detail"/> empty. Left out on every other box.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AlertDto>? Alerts { get; init; }
}

public sealed record SystemClusterDetail(IReadOnlyList<SystemStatusReplica> Replicas);
public sealed record SystemPluginFault(string ReplicaId, Guid InstanceId, string PluginTypeId, string Message)
{
    /// <summary>The pool supervisor's state of a pooled instance: Starting, Running, Stopping, BackingOff, Refused or Unknown. Left out
    /// for an instance no supervisor drives.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SupervisorState { get; init; }
}
public sealed record SystemPluginSecretWait(string ReplicaId, Guid InstanceId, string Reason);
/// <summary>An enabled instance whose fleet-wide health is Degraded, NotConfigured, Unhealthy or Faulted for a reason no load
/// fault or secret wait names. Cause is Plugin, Workload, Session or Pool; ReplicaId is set only when the plugin's report decided.</summary>
public sealed record SystemPluginHealthIssue(string? ReplicaId, Guid InstanceId, string HealthStatus, string? Message, string Cause)
{
    /// <summary>The pool supervisor's state of a pooled instance: Starting, Running, Stopping, BackingOff, Refused or Unknown. Left out
    /// for an instance no supervisor drives.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SupervisorState { get; init; }
}
public sealed record SystemPluginsDetail(IReadOnlyList<SystemPluginFault> Faults, IReadOnlyList<SystemPluginSecretWait> WaitingForSecrets)
{
    /// <summary>Null and
    /// left out when empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SystemPluginHealthIssue>? Unhealthy { get; init; }
}
public sealed record SystemSecretProviderStatus(string ReplicaId, string ProviderId, string Status, string? Reason, DateTimeOffset CheckedAtUtc);
public sealed record SystemSecretsDetail(IReadOnlyList<SystemSecretProviderStatus> Providers, int UnresolvedSecretReferences, DateTimeOffset? UnresolvedSecretReferencesScannedAtUtc);
/// <summary>One workload with its plugin instance and the engine's reason for its state. <c>Id</c> keys its volumes and gateway
/// session; <c>PluginInstanceId</c> is the instance every plugin page is keyed on.</summary>
public sealed record SystemWorkloadState(Guid Id, string State, bool NeedsAttention, Guid PluginInstanceId, string WorkloadId, string DisplayName,
    string? StateMessage = null);

/// <summary>Names a workload instance id by its plugin instance, for rows that carry only the workload's id.</summary>
public sealed record SystemWorkloadIdentity(Guid WorkloadInstanceId, Guid PluginInstanceId, string WorkloadId, string DisplayName);

/// <summary>The gateway status plus the identity of each workload instance it mentions.</summary>
public sealed record SystemGatewayDetail(
    IReadOnlyList<Reeve.Contracts.Workloads.WorkloadGatewaySessionDto> LiveSessions,
    int LiveSessionCount,
    IReadOnlyList<Reeve.Contracts.Workloads.WorkloadHandshakeFailureDto> RecentHandshakeFailures,
    int LastSeenConnectedFromDiagnostics,
    int TotalInstancesWithDiagnostics,
    IReadOnlyList<SystemWorkloadIdentity> Workloads);
public sealed record SystemWorkloadVolumeDetail(Guid WorkloadInstanceId, bool ProviderAvailable, IReadOnlyList<Reeve.Workloads.Abstractions.Contracts.WorkloadVolumeStatus> Volumes, string? Message);
public sealed record SystemWorkloadsDetail(IReadOnlyList<SystemWorkloadState> Workloads, IReadOnlyList<SystemWorkloadVolumeDetail> Volumes, int VolumesAwaitingDecision);
public sealed record SystemCertificatesDetail(IReadOnlyList<SystemCertificateDto> Certificates);

/// <summary>One replica's reported and boot-state view. <c>ExpectedToReport</c> is false for a history-only row; <c>LastSeenLiveUtc</c> is its last sign of life.
/// <c>RefusalReason</c> is set while its latest boot-state record is a start-up window refusal, at <c>LastFailureUtc</c>.</summary>
public sealed record SystemStatusReplica(
    string ReplicaId,
    string BootState,
    int ConsecutiveFailures,
    DateTimeOffset? LastFailureUtc,
    string? LastFailureReason,
    string? BuildVersion,
    bool? SafeMode,
    string? SafeModeReason,
    DateTimeOffset? ReportedAtUtc,
    bool ExpectedToReport = true,
    DateTimeOffset? LastSeenLiveUtc = null,
    IReadOnlyList<string>? HeldUnitKinds = null,
    string? RefusalReason = null);

/// <summary>Detail of the cluster box: every running replica, by id.</summary>
public sealed record SystemReplicasDetail(IReadOnlyList<SystemReplica> Replicas);

/// <summary>One running replica. <c>IsCurrent</c> marks the replica that serves this response; <c>Answered</c> is false when the replica
/// did not answer the request for its report.</summary>
public sealed record SystemReplica(
    string ReplicaId,
    string Build,
    string Address,
    DateTimeOffset StartedAtUtc,
    bool IsCurrent,
    bool Answered);

/// <summary><see cref="Confirm"/> must be true, or the restart is refused.</summary>
public sealed record SystemReplicaRestartRequest(bool Confirm);

/// <summary>The replica that accepted the restart. <c>IsCurrent</c> is true when it is the one that serves this response.</summary>
public sealed record SystemReplicaRestartResponse(string ReplicaId, bool IsCurrent);

/// <summary>The <c>errorCode</c> of a refused request to one replica.</summary>
public static class SystemReplicaErrorCodes
{
    /// <summary>400: the body did not carry <c>"confirm": true</c>.</summary>
    public const string RestartConfirmRequired = "REPLICA_RESTART_CONFIRM_REQUIRED";

    /// <summary>404: no running replica has the id.</summary>
    public const string NotRunning = "REPLICA_NOT_RUNNING";

    /// <summary>503: the replica is running and did not answer in time.</summary>
    public const string NoAnswer = "REPLICA_NO_ANSWER";
}

/// <summary>Recent logs from the requested replica's in-process diagnostic buffer.</summary>
public sealed record SystemReplicaLogsResponse(
    string ReplicaId,
    IReadOnlyList<SystemLogLine> Lines,
    bool Truncated);

/// <summary>One line of a replica's recent log.</summary>
public sealed record SystemLogLine(DateTimeOffset TimestampUtc, string Level, string Message, string? Exception);

public sealed record SystemCertificateDto(
    string Source,
    string Subject,
    string Issuer,
    string Thumbprint,
    DateTimeOffset NotBeforeUtc,
    DateTimeOffset NotAfterUtc,
    bool Valid,
    bool Expired,
    bool ExpiresWithin30Days);

public sealed record SystemKeyRingDto(
    string Posture,
    string? ActiveKekVersion,
    string? OldestKekVersion,
    int KeyCount,
    int WrappedKeyCount,
    int KeysUsingOlderKek);
