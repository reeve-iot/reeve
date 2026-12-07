using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>Self bootstrap/config projection returned by <c>GET /api/workloads/self</c> — the instance is
/// read from the authenticated token's claim only (no route/query/body id), so a sidecar can only ever read its own config. Secret values are masked to <c>"***"</c>.</summary>
public sealed record WorkloadSelfResponse
{
    /// <summary>The caller instance's identity — the token→instance binding target.</summary>
    [JsonPropertyName("instanceId")]
    public required Guid InstanceId { get; init; }

    /// <summary>The module this instance belongs to.</summary>
    [JsonPropertyName("moduleId")]
    public required string ModuleId { get; init; }

    /// <summary>The manifest workload id this instance materializes.</summary>
    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    /// <summary>SHA-256 of the desired (rendered) spec — the sidecar's <c>REEVE_SPEC_HASH</c>; null before first render.</summary>
    [JsonPropertyName("specHash")]
    public string? SpecHash { get; init; }

    /// <summary>The deploying module/app version (<c>REEVE_APP_VERSION</c>); null when the image does not report a version.</summary>
    [JsonPropertyName("appVersion")]
    public string? AppVersion { get; init; }

    /// <summary>The effective session-gateway base URL the sidecar dials (<c>REEVE_GATEWAY_URL</c>); null when unset.</summary>
    [JsonPropertyName("gatewayUrl")]
    public string? GatewayUrl { get; init; }

    /// <summary>The backend's externally-reachable base URL (<c>bootstrap:backendBaseUrl</c>); null when unset.</summary>
    [JsonPropertyName("backendBaseUrl")]
    public string? BackendBaseUrl { get; init; }

    /// <summary>The instance's resolved install-time parameters, <c>name → (string|null)</c>. Any value not
    /// positively declared a non-password type by the manifest is masked to <c>"***"</c> (default-deny, fail closed).</summary>
    [JsonPropertyName("parameters")]
    public required IReadOnlyDictionary<string, string?> Parameters { get; init; }

    /// <summary>The pinned Service-DNS host name of each sibling workload of this instance's plugin, keyed by
    /// sibling <c>workloadId</c>. Excludes the caller's own workload; empty when the plugin declares no other workloads.</summary>
    [JsonPropertyName("siblingWorkloadHosts")]
    public required IReadOnlyDictionary<string, string> SiblingWorkloadHosts { get; init; }
}
