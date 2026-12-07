using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

/// <summary>The consent-step projection for one release. A preview that could not be built is <see cref="Ok"/>
/// false with an error, never an empty all-clear.</summary>
public sealed record WorkloadConsentPreviewResponse
{
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("repositoryId")]
    public Guid RepositoryId { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("pluginTypeId")]
    public string? ModuleId { get; init; }

    /// <summary>The provider the projection was computed for, or null when the request named none.</summary>
    [JsonPropertyName("provider")]
    public WorkloadProviderId? Provider { get; init; }

    /// <summary>True when any previewed workload needs <c>workloads.approve</c>.</summary>
    [JsonPropertyName("requiresApprove")]
    public bool RequiresApprove { get; init; }

    [JsonPropertyName("workloads")]
    public IReadOnlyList<WorkloadConsentProjection> Workloads { get; init; } = [];

    public static WorkloadConsentPreviewResponse Blocked(string error, Guid repositoryId = default, string? version = null) => new()
    {
        Ok = false,
        Error = error,
        RepositoryId = repositoryId,
        Version = version,
    };
}

/// <summary>The consent projection for one workload. Severity is Reeve's; author prose stays in the
/// <c>author*</c> fields.</summary>
public sealed record WorkloadConsentProjection
{
    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    [JsonPropertyName("imageRef")]
    public required string ImageRef { get; init; }

    [JsonPropertyName("imageDigest")]
    public string? ImageDigest { get; init; }

    [JsonPropertyName("registryHost")]
    public required string RegistryHost { get; init; }

    /// <summary>True when the image registry differs from the plugin artifact's own registry.</summary>
    [JsonPropertyName("crossRegistry")]
    public required bool CrossRegistry { get; init; }

    [JsonPropertyName("privileges")]
    public IReadOnlyList<ConsentPrivilegeItem> Privileges { get; init; } = [];

    [JsonPropertyName("volumes")]
    public IReadOnlyList<ConsentVolumeItem> Volumes { get; init; } = [];

    [JsonPropertyName("authorDisplayName")]
    public string? AuthorDisplayName { get; init; }

    [JsonPropertyName("authorDescription")]
    public string? AuthorDescription { get; init; }

    [JsonPropertyName("authorMdnsJustification")]
    public string? AuthorMdnsJustification { get; init; }

    /// <summary>The <c>unsupportedPodPatch</c> body exactly as authored, or null when there is none.</summary>
    [JsonPropertyName("unsupportedPodPatch")]
    public string? UnsupportedPodPatch { get; init; }

    [JsonPropertyName("dangerousPointers")]
    public IReadOnlyList<DangerousPointerAnnotation> DangerousPointers { get; init; } = [];

    [JsonPropertyName("requiresApprove")]
    public required bool RequiresApprove { get; init; }

    /// <summary>Every reserved parameter for this workload and provider; only renderable ones are shown.</summary>
    [JsonPropertyName("reservedParameters")]
    public IReadOnlyList<WorkloadReservedParameterDescriptor> ReservedParameters { get; init; } = [];
}

/// <summary>One itemized privilege line, projected from <c>ConsentPrivilegeCatalog</c> by both itemizers.</summary>
public sealed record ConsentPrivilegeItem
{
    /// <summary>Stable machine code, e.g. <c>privileged</c> or <c>capability.SYS_ADMIN</c>.</summary>
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("label")]
    public required string Label { get; init; }

    /// <summary>One of <see cref="ConsentSeverity"/>.</summary>
    [JsonPropertyName("severity")]
    public required string Severity { get; init; }
}

public static class ConsentSeverity
{
    public const string Danger = "danger";
    public const string Info = "info";
}

/// <summary>One volume line, informational.</summary>
public sealed record ConsentVolumeItem
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("size")]
    public required string Size { get; init; }

    /// <summary><c>cache</c>, <c>recoverable</c> or <c>critical</c>.</summary>
    [JsonPropertyName("criticality")]
    public required string Criticality { get; init; }

    [JsonPropertyName("criticalityDescription")]
    public required string CriticalityDescription { get; init; }
}

/// <summary>The workloads of an installed plugin type whose recorded consent no longer covers what they require,
/// such as the privileged mode a provider needs to open a bound device. Empty when consent covers every workload.</summary>
public sealed record WorkloadConsentRenewalResponse
{
    [JsonPropertyName("pluginTypeId")]
    public required string PluginTypeId { get; init; }

    [JsonPropertyName("workloads")]
    public IReadOnlyList<WorkloadConsentRenewalWorkload> Workloads { get; init; } = [];

    /// <summary>The fingerprint of exactly what consenting records; a consent request echoes it and is refused when the
    /// requirements changed since. Null when there is nothing to consent to.</summary>
    [JsonPropertyName("requirementsFingerprint")]
    public string? RequirementsFingerprint { get; init; }

    /// <summary>Whether every listed workload can be consented to here. When false, the workloads that cannot name
    /// their <see cref="WorkloadConsentRenewalWorkload.ReinstallReason"/> and only a reinstall of the plugin records
    /// their consent.</summary>
    [JsonPropertyName("renewable")]
    public bool Renewable { get; init; }

    /// <summary>Whether consenting widens beyond the baseline, so it is refused while the <c>PrivilegedInstall</c>
    /// switch is off.</summary>
    [JsonPropertyName("requiresPrivilegedInstall")]
    public bool RequiresPrivilegedInstall { get; init; }
}

/// <summary>Consent to what <see cref="WorkloadConsentRenewalResponse"/> listed.</summary>
public sealed record WorkloadConsentRenewalRequest
{
    /// <summary>The <see cref="WorkloadConsentRenewalResponse.RequirementsFingerprint"/> the operator reviewed.</summary>
    [JsonPropertyName("requirementsFingerprint")]
    [StringLength(256)]
    public required string RequirementsFingerprint { get; init; }
}

/// <summary>One workload whose recorded consent does not cover its current requirements.</summary>
public sealed record WorkloadConsentRenewalWorkload
{
    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    /// <summary>Everything the workload requires now, itemized as the consent preview itemizes it.</summary>
    [JsonPropertyName("privileges")]
    public IReadOnlyList<ConsentPrivilegeItem> Privileges { get; init; } = [];

    /// <summary>What the recorded consent does not cover.</summary>
    [JsonPropertyName("uncovered")]
    public IReadOnlyList<string> Uncovered { get; init; } = [];

    /// <summary>Why consent for this workload cannot be given here and needs a reinstall of the plugin, such as a
    /// changed kind, network mode or unsupported pod patch. Null when it can be given here.</summary>
    [JsonPropertyName("reinstallReason")]
    public string? ReinstallReason { get; init; }
}
