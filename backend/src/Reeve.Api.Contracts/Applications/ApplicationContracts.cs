using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Applications;

/// <summary>A kind of application this build of Reeve can deploy, with the version of its manifest.</summary>
public sealed record ApplicationTypeDto
{
    [JsonPropertyName("typeId")]
    public required string TypeId { get; init; }

    [JsonPropertyName("displayName")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("singleton")]
    public required bool Singleton { get; init; }

    /// <summary>The type's deployment manifest at <see cref="Version"/>, as JSON.</summary>
    [JsonPropertyName("deploymentJson")]
    public required string DeploymentJson { get; init; }
}

/// <summary>A deployed application and the workloads it owns.</summary>
public sealed record ApplicationDto
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("typeId")]
    public required string TypeId { get; init; }

    [JsonPropertyName("displayName")]
    public required string DisplayName { get; init; }

    /// <summary>False while the operator has stopped the application; its workloads are then held.</summary>
    [JsonPropertyName("enabled")]
    public required bool Enabled { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public required DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>The version of the manifest its workloads run; null once its workload group is gone.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; init; }

    /// <summary>The deployment manifest at <see cref="Version"/>, as JSON; null when no record of it exists.</summary>
    [JsonPropertyName("deploymentJson")]
    public string? DeploymentJson { get; init; }

    /// <summary>The version this build of Reeve has of the application's type when it differs from
    /// <see cref="Version"/>, so the application can be updated to it; null otherwise.</summary>
    [JsonPropertyName("availableVersion")]
    public string? AvailableVersion { get; init; }

    /// <summary>The update of the application that is running, read through the workload update endpoints; null
    /// when none is.</summary>
    [JsonPropertyName("updateIntentId")]
    public Guid? UpdateIntentId { get; init; }

    [JsonPropertyName("workloads")]
    public IReadOnlyList<ApplicationWorkloadDto> Workloads { get; init; } = [];
}

/// <summary>One workload of an application. Its parameters are edited through the workload endpoints.</summary>
public sealed record ApplicationWorkloadDto
{
    [JsonPropertyName("workloadInstanceId")]
    public required Guid WorkloadInstanceId { get; init; }

    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }
}

/// <summary>The values an operator proposes for a deployment, to preview what it would require.</summary>
public sealed record ApplicationPreviewRequest
{
    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }

    [JsonPropertyName("provider")]
    public WorkloadProviderId? Provider { get; init; }
}

/// <summary>What deploying an application with the proposed values would require. Deploying consents to exactly
/// this, so the deploy request echoes <see cref="RequirementsFingerprint"/>.</summary>
public sealed record ApplicationPreviewResponse
{
    [JsonPropertyName("consent")]
    public required WorkloadConsentPreviewResponse Consent { get; init; }

    /// <summary>Null when the deployment cannot be previewed; <see cref="WorkloadConsentPreviewResponse.Ok"/> then
    /// says why.</summary>
    [JsonPropertyName("requirementsFingerprint")]
    public string? RequirementsFingerprint { get; init; }

    /// <summary>Whether deploying widens beyond the baseline, so it is refused while the <c>PrivilegedInstall</c>
    /// switch is off.</summary>
    [JsonPropertyName("requiresPrivilegedInstall")]
    public bool RequiresPrivilegedInstall { get; init; }
}

/// <summary>Deploys an application. Sending it is the operator's consent to what the preview listed.</summary>
public sealed record ApplicationDeployRequest
{
    [JsonPropertyName("displayName")]
    [StringLength(200)]
    public string? DisplayName { get; init; }

    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }

    /// <summary>The <see cref="ApplicationPreviewResponse.RequirementsFingerprint"/> the operator reviewed.</summary>
    [JsonPropertyName("requirementsFingerprint")]
    [StringLength(256)]
    public required string RequirementsFingerprint { get; init; }
}

/// <summary>The values an operator proposes for updating an application to the version this build has. Values
/// left out keep what the application runs with.</summary>
public sealed record ApplicationUpdatePreviewRequest
{
    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }
}

/// <summary>What the application would require once updated with the proposed values. Updating consents to
/// exactly this, so the update request echoes <see cref="RequirementsFingerprint"/>.</summary>
public sealed record ApplicationUpdatePreviewResponse
{
    [JsonPropertyName("fromVersion")]
    public required string FromVersion { get; init; }

    [JsonPropertyName("toVersion")]
    public required string ToVersion { get; init; }

    /// <summary>The type's deployment manifest at <see cref="ToVersion"/>, as JSON.</summary>
    [JsonPropertyName("deploymentJson")]
    public required string DeploymentJson { get; init; }

    [JsonPropertyName("consent")]
    public required WorkloadConsentPreviewResponse Consent { get; init; }

    /// <summary>Null when the update cannot be previewed; <see cref="WorkloadConsentPreviewResponse.Ok"/> then
    /// says why.</summary>
    [JsonPropertyName("requirementsFingerprint")]
    public string? RequirementsFingerprint { get; init; }

    /// <summary>Whether the update needs a privilege beyond the baseline that the application's recorded consent
    /// does not cover, so it is refused while the <c>PrivilegedInstall</c> switch is off.</summary>
    [JsonPropertyName("requiresPrivilegedInstall")]
    public bool RequiresPrivilegedInstall { get; init; }
}

/// <summary>Updates an application to the version this build has. Sending it is the operator's consent to what
/// the update preview listed.</summary>
public sealed record ApplicationUpdateRequest
{
    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }

    /// <summary>The <see cref="ApplicationUpdatePreviewResponse.RequirementsFingerprint"/> the operator reviewed.</summary>
    [JsonPropertyName("requirementsFingerprint")]
    [StringLength(256)]
    public required string RequirementsFingerprint { get; init; }
}

/// <summary>Starts or stops an application without removing it.</summary>
public sealed record ApplicationEnabledRequest
{
    [JsonPropertyName("enabled")]
    public required bool Enabled { get; init; }
}

/// <summary>What bringing every plugin pool to the manifest this build has would require. Reeve keeps the pools of an
/// installation on one manifest version, so they are updated together. Reeve starts the update on its own when every
/// pool is running, its consent can be previewed, no pool's last update to this version ended without completing, and
/// the update neither widens what a pool was allowed nor needs the <c>PrivilegedInstall</c> switch; otherwise the operator
/// reviews it and sends <see cref="PluginPoolsUpdateRequest"/>.</summary>
public sealed record PluginPoolsUpdatePreviewResponse
{
    [JsonPropertyName("fromVersion")]
    public required string FromVersion { get; init; }

    [JsonPropertyName("toVersion")]
    public required string ToVersion { get; init; }

    /// <summary>The <c>plugin-pool</c> deployment manifest at <see cref="ToVersion"/>, as JSON.</summary>
    [JsonPropertyName("deploymentJson")]
    public required string DeploymentJson { get; init; }

    /// <summary>Whether Reeve starts this update on its own, as the summary of this type describes.</summary>
    [JsonPropertyName("automatic")]
    public required bool Automatic { get; init; }

    [JsonPropertyName("pools")]
    public required IReadOnlyList<PluginPoolUpdatePreview> Pools { get; init; }
}

/// <summary>One pool's part of <see cref="PluginPoolsUpdatePreviewResponse"/>. <c>PoolId</c> and <c>PoolName</c> are
/// absent for an application no pool row names. <c>RequirementsFingerprint</c> is null when the pool's consent cannot be
/// previewed, and <c>Consent.Ok</c> then says why. <c>WidensConsent</c> is whether the update requires more than the
/// pool was allowed so far, and <c>RequiresPrivilegedInstall</c> whether that more is a privilege beyond the baseline.
/// <c>LastUpdateFailed</c> is whether the pool's last update to this version ended without completing, so Reeve does not
/// start it again on its own.</summary>
public sealed record PluginPoolUpdatePreview
{
    [JsonPropertyName("applicationId")]
    public required Guid ApplicationId { get; init; }

    [JsonPropertyName("poolId")]
    public string? PoolId { get; init; }

    [JsonPropertyName("poolName")]
    public string? PoolName { get; init; }

    [JsonPropertyName("enabled")]
    public required bool Enabled { get; init; }

    [JsonPropertyName("lastUpdateFailed")]
    public bool LastUpdateFailed { get; init; }

    [JsonPropertyName("consent")]
    public required WorkloadConsentPreviewResponse Consent { get; init; }

    [JsonPropertyName("requirementsFingerprint")]
    public string? RequirementsFingerprint { get; init; }

    [JsonPropertyName("widensConsent")]
    public bool WidensConsent { get; init; }

    [JsonPropertyName("requiresPrivilegedInstall")]
    public bool RequiresPrivilegedInstall { get; init; }
}

/// <summary>Starts updating every plugin pool together: one entry per pool's application with the requirements
/// fingerprint the operator reviewed for it. It is refused when the pools changed since the review.</summary>
public sealed record PluginPoolsUpdateRequest
{
    [JsonPropertyName("pools")]
    public required IReadOnlyList<PluginPoolUpdateConsent> Pools { get; init; }
}

/// <summary>A pool's application and the <see cref="PluginPoolUpdatePreview.RequirementsFingerprint"/> reviewed for it.</summary>
public sealed record PluginPoolUpdateConsent
{
    [JsonPropertyName("applicationId")]
    public required Guid ApplicationId { get; init; }

    [JsonPropertyName("requirementsFingerprint")]
    [StringLength(256)]
    public required string RequirementsFingerprint { get; init; }
}

/// <summary>The update cohort that brings the pools to the new manifest, read through <c>api/workloads/updates</c>.</summary>
public sealed record PluginPoolsUpdateStartedResponse
{
    [JsonPropertyName("cohortId")]
    public Guid? CohortId { get; init; }
}
