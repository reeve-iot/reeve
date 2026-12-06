using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Reeve.Contracts.Validation;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

/// <summary>Request body for both install-preview endpoints' shared inputs: the marketplace release to preview and
/// the operator's in-progress parameter values, which the preview resolves against manifest defaults.</summary>
public sealed record WorkloadInstallPreviewRequest
{
    [JsonPropertyName("repositoryId")]
    public required Guid RepositoryId { get; init; }

    [JsonPropertyName("version")]
    [StringLength(256)]
    [NoControlCharacters]
    public required string Version { get; init; }

    /// <summary>Operator-entered parameter values (name → value|null). Null/omitted ⇒ resolve against defaults.</summary>
    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }

    /// <summary>The provider the operator picked, or <c>null</c> when it has not been picked yet. OPTIONAL because
    /// the consent fetch precedes the Provider step; a provider-less request computes only the declared posture.</summary>
    [JsonPropertyName("provider")]
    public WorkloadProviderId? Provider { get; init; }
}

/// <summary>Request body for the preflight endpoint: the shared preview inputs plus the provider whose
/// <c>PreflightAsync</c> the operator picked on the Provider step.</summary>
public sealed record WorkloadPreflightPreviewRequest
{
    [JsonPropertyName("repositoryId")]
    public required Guid RepositoryId { get; init; }

    [JsonPropertyName("version")]
    [StringLength(256)]
    [NoControlCharacters]
    public required string Version { get; init; }

    [JsonPropertyName("provider")]
    public required WorkloadProviderId Provider { get; init; }

    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }
}
