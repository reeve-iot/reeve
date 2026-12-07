using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>The three URLs the host's workload gateways are reachable at, as the gateway resource carries them.
/// A null property means that gateway is unset, and the PUT clears it: the body is a full replace.</summary>
public sealed record WorkloadGatewaySettingsDto
{
    /// <summary>The container-runtime gateway URL, or null when unset.</summary>
    [JsonPropertyName("dockerGatewayUrl")]
    public string? DockerGatewayUrl { get; init; }

    /// <summary>The Kubernetes gateway URL, or null when unset.</summary>
    [JsonPropertyName("kubernetesGatewayUrl")]
    public string? KubernetesGatewayUrl { get; init; }

    /// <summary>The externally reachable gateway URL, or null when unset.</summary>
    [JsonPropertyName("manualExternalGatewayUrl")]
    public string? ManualExternalGatewayUrl { get; init; }
}
