using System.Text.Json.Serialization;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

/// <summary>Result of <c>POST …/test</c>: a provider capability probe. Every field is optional and
/// provider-specific. No probe registered ⇒ <see cref="ProbeAvailable"/> is false (a 200, not an error).</summary>
public sealed record WorkloadProviderProbeResult
{
    /// <summary>The provider that was probed (the requested override, or the effective provider).</summary>
    [JsonPropertyName("provider")]
    public required WorkloadProviderId Provider { get; init; }

    /// <summary>False when no probe implementation is compiled into this build for <see cref="Provider"/>.</summary>
    [JsonPropertyName("probeAvailable")]
    public required bool ProbeAvailable { get; init; }

    /// <summary>Human-readable summary (e.g. "probe not available in this build", or a probe's status line).</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>k8s: whether the ServiceAccount can list nodes.</summary>
    [JsonPropertyName("canListNodes")]
    public bool? CanListNodes { get; init; }

    /// <summary>k8s: discovered StorageClass names.</summary>
    [JsonPropertyName("storageClasses")]
    public IReadOnlyList<string>? StorageClasses { get; init; }

    /// <summary>k8s: Pod Security Admission enforcement labels on the target namespace.</summary>
    [JsonPropertyName("psaEnforcementLabels")]
    public IReadOnlyDictionary<string, string>? PsaEnforcementLabels { get; init; }

    /// <summary>k8s: whether the API server is reachable.</summary>
    [JsonPropertyName("apiServerReachable")]
    public bool? ApiServerReachable { get; init; }

    /// <summary>True only when the connection itself failed (bad/untrusted kubeconfig, or a 401), as distinct
    /// from a reachable server answering 401 or 403.</summary>
    [JsonPropertyName("connectionFailed")]
    public bool? ConnectionFailed { get; init; }

    /// <summary>docker: the daemon's reported API version.</summary>
    [JsonPropertyName("dockerApiVersion")]
    public string? DockerApiVersion { get; init; }

    /// <summary>Registry pull-auth probe outcome (per configured registryCredentials).</summary>
    [JsonPropertyName("registryPullAuthResult")]
    public string? RegistryPullAuthResult { get; init; }

    /// <summary>manual: whether the external gateway URL accepted a WS handshake, a 401 included. Null for
    /// non-manual probes.</summary>
    [JsonPropertyName("gatewayReachable")]
    public bool? GatewayReachable { get; init; }

    /// <summary>manual: whether the gateway accepted a WebSocket upgrade. Null for non-manual probes, and when the
    /// manual probe checked the base URL's reachability alone.</summary>
    [JsonPropertyName("webSocketUpgradeSupported")]
    public bool? WebSocketUpgradeSupported { get; init; }

    /// <summary>manual: non-blocking warnings for <c>externalGatewayUrl</c>. Null for non-manual probes; empty
    /// when nothing to warn about.</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string>? Warnings { get; init; }
}
