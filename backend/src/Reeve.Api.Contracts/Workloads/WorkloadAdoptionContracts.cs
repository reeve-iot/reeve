using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>The evidence payload for the force-adopt action, verified before anything is changed or deleted. All
/// fields are optional — but weaker evidence verifies against less.</summary>
public sealed record AdoptWorkloadRequest
{
    /// <summary>Labels every resource in the candidate must carry (key ⇒ exact expected value).</summary>
    [JsonPropertyName("expectedLabels")]
    public IReadOnlyDictionary<string, string>? ExpectedLabels { get; init; }

    /// <summary>The container image ref the workload object must run, when asserted.</summary>
    [JsonPropertyName("expectedImage")]
    [StringLength(512)]
    public string? ExpectedImage { get; init; }

    /// <summary>The PVC names the candidate must include (the PVC-binding evidence).</summary>
    [JsonPropertyName("expectedPvcNames")]
    public IReadOnlyList<string>? ExpectedPvcNames { get; init; }
}
