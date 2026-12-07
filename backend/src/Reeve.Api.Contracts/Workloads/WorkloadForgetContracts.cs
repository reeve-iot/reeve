using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>Whether a workload can be forgotten now. Only a row Terminating for longer than the stuck-warning
/// threshold is offered, which is when the stuck-teardown issue is raised.</summary>
public sealed record WorkloadForgetAvailabilityResponse
{
    [JsonPropertyName("workloadInstanceId")]
    public required Guid WorkloadInstanceId { get; init; }

    [JsonPropertyName("available")]
    public required bool Available { get; init; }

    /// <summary>For a Terminating row that is not stuck yet, when it becomes so; null otherwise.</summary>
    [JsonPropertyName("eligibleAtUtc")]
    public DateTimeOffset? EligibleAtUtc { get; init; }

    /// <summary>Why a Terminating, stuck row cannot be forgotten yet; null otherwise.</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>A volume the forgotten workload declared. The platform deleted nothing on the environment side.</summary>
public sealed record WorkloadForgetVolume
{
    [JsonPropertyName("volumeId")]
    public required string VolumeId { get; init; }

    [JsonPropertyName("resourceName")]
    public required string ResourceName { get; init; }
}

/// <summary>What the platform did not remove when it forgot a workload. All of it is the operator's to clean up.</summary>
public sealed record WorkloadForgetResponse
{
    [JsonPropertyName("workloadInstanceId")]
    public required Guid WorkloadInstanceId { get; init; }

    [JsonPropertyName("pluginInstanceId")]
    public required Guid PluginInstanceId { get; init; }

    [JsonPropertyName("pluginTypeId")]
    public required string PluginTypeId { get; init; }

    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    /// <summary>The provider the runtime may still run on, or null when the row was never bound to one.</summary>
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    /// <summary>The retention the uninstall chose, which the teardown did not carry out.</summary>
    [JsonPropertyName("retention")]
    public required string Retention { get; init; }

    [JsonPropertyName("terminatingSinceUtc")]
    public required DateTimeOffset TerminatingSinceUtc { get; init; }

    [JsonPropertyName("lastTeardownMessage")]
    public string? LastTeardownMessage { get; init; }

    [JsonPropertyName("volumes")]
    public required IReadOnlyList<WorkloadForgetVolume> Volumes { get; init; }

    /// <summary>Retained volumes the row had claimed for a restore; the claims are kept so no other restore takes them.</summary>
    [JsonPropertyName("restoreClaims")]
    public required IReadOnlyList<string> RestoreClaims { get; init; }

    /// <summary>Why the workload's credentials are still active, or null when they were revoked.</summary>
    [JsonPropertyName("credentialRevokeError")]
    public string? CredentialRevokeError { get; init; }
}
