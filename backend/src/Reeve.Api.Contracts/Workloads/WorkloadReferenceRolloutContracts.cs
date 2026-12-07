using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>A pending password-reference rollout for one workload instance. Values are never returned.</summary>
public sealed record WorkloadReferenceRolloutItem
{
    [JsonPropertyName("parameterName")]
    public required string ParameterName { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }
}

/// <summary>Pending password-reference rollouts for one workload instance.</summary>
public sealed record WorkloadReferenceRolloutPendingResponse
{
    [JsonPropertyName("items")]
    public IReadOnlyList<WorkloadReferenceRolloutItem> Items { get; init; } = [];
}
