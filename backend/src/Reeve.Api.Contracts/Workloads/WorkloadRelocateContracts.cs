using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>The body of <c>POST …/relocate/plan</c> — the new node-selector label→value map.</summary>
public sealed record RelocateRequest
{
    [JsonPropertyName("nodeSelector")]
    public IReadOnlyDictionary<string, string>? NodeSelector { get; init; }
}

/// <summary>The body of <c>POST …/relocate/execute</c> — the new node-selector label→value map.</summary>
public sealed record RelocateExecuteRequest
{
    [JsonPropertyName("nodeSelector")]
    public IReadOnlyDictionary<string, string>? NodeSelector { get; init; }
}

/// <summary>The relocate plan projected for the wire.</summary>
public sealed record RelocatePlanResponse
{
    [JsonPropertyName("workloadInstanceId")]
    public required Guid WorkloadInstanceId { get; init; }

    [JsonPropertyName("newNodeSelector")]
    public required IReadOnlyDictionary<string, string> NewNodeSelector { get; init; }

    /// <summary>A warning, not a delete set: volumes whose data stays on a node the new selector excludes.</summary>
    [JsonPropertyName("nodeBoundVolumes")]
    public required IReadOnlyList<NodeBoundVolumeResponse> NodeBoundVolumes { get; init; }

    /// <summary>A warning, not a delete set: volumes for which the node-bound check could not run, so each may be pinned to a node the new selector excludes.</summary>
    [JsonPropertyName("unverifiedVolumes")]
    public IReadOnlyList<UnverifiedVolumeResponse> UnverifiedVolumes { get; init; } = [];
}

/// <summary>One volume whose PersistentVolume is bound to a node the new selector excludes.</summary>
public sealed record NodeBoundVolumeResponse
{
    [JsonPropertyName("volumeId")]
    public required string VolumeId { get; init; }

    [JsonPropertyName("criticality")]
    public required string Criticality { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("pvcName")]
    public required string PvcName { get; init; }

    [JsonPropertyName("boundNode")]
    public required string BoundNode { get; init; }
}

/// <summary>One volume whose binding to a node the relocate plan could not verify.</summary>
public sealed record UnverifiedVolumeResponse
{
    [JsonPropertyName("volumeId")]
    public required string VolumeId { get; init; }

    [JsonPropertyName("criticality")]
    public required string Criticality { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("pvcName")]
    public required string PvcName { get; init; }
}

/// <summary>The successful-relocate response.</summary>
public sealed record RelocateExecuteResponse
{
    [JsonPropertyName("workloadInstanceId")]
    public required Guid WorkloadInstanceId { get; init; }

    [JsonPropertyName("newNodeSelector")]
    public required IReadOnlyDictionary<string, string> NewNodeSelector { get; init; }

    /// <summary>The volumes left on their node: the pod will not start until the operator moves that data.</summary>
    [JsonPropertyName("nodeBoundVolumes")]
    public required IReadOnlyList<NodeBoundVolumeResponse> NodeBoundVolumes { get; init; }

    [JsonPropertyName("redeployTriggered")]
    public required bool RedeployTriggered { get; init; }
}
