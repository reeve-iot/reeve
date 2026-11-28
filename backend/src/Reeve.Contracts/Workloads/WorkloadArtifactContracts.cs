using System.Text.Json.Serialization;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

/// <summary>The 200 body for a manual-mode artifact render: the requested format, the externalGatewayUrl
/// status/warnings, whether a live gateway token was revealed, and the per-workload rendered artifacts.</summary>
public sealed record WorkloadArtifactResponse
{
    /// <summary>The workload instance the artifacts were rendered for (its plugin instance's siblings are included).</summary>
    [JsonPropertyName("instanceId")]
    public required Guid InstanceId { get; init; }

    /// <summary>The requested artifact format token: <c>compose</c> | <c>kubernetes</c> | <c>helm-values</c> | <c>env</c>.</summary>
    [JsonPropertyName("format")]
    public required string Format { get; init; }

    /// <summary>The validated manual externalGatewayUrl baked into the artifacts. Never null on success.</summary>
    [JsonPropertyName("externalGatewayUrl")]
    public required string ExternalGatewayUrl { get; init; }

    /// <summary>Non-blocking preflight warnings (e.g. a plain <c>ws://</c> URL where <c>wss://</c> is recommended).</summary>
    [JsonPropertyName("externalGatewayUrlWarnings")]
    public IReadOnlyList<string> ExternalGatewayUrlWarnings { get; init; } = [];

    /// <summary>True when a live gateway token was revealed into the artifacts (only on a reveal request).</summary>
    [JsonPropertyName("tokenRevealed")]
    public required bool TokenRevealed { get; init; }

    /// <summary>The per-workload rendered artifact(s), one per workload of the instance's plugin (keyed by workloadId).</summary>
    [JsonPropertyName("workloads")]
    public required IReadOnlyList<RenderedWorkloadArtifactDto> Workloads { get; init; }
}
