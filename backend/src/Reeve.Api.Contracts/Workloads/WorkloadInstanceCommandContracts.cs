using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>The 200 body for a successful lifecycle command: the instance id and resulting state.</summary>
public sealed record WorkloadInstanceCommandResponse
{
    [JsonPropertyName("workloadInstanceId")]
    public required Guid WorkloadInstanceId { get; init; }

    /// <summary>The instance state after the command, as its domain-enum string name.</summary>
    [JsonPropertyName("state")]
    public required string State { get; init; }

    /// <summary>Optional operator-facing guidance alongside <see cref="State"/>. Null unless the state name is
    /// self-explanatory; set on the NoTargets scan arm so the body isn't just the opaque State token.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }
}

/// <summary>The request body for a runtime parameter edit: <c>name → (string|null)</c>. "***" retains a
/// password's stored value; omitted keys also keep their stored value — a partial edit is a merge.</summary>
public sealed record WorkloadParameterEditRequest
{
    /// <summary>The operator parameter values to apply (<c>name → (string|null)</c>). Never null in practice.</summary>
    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?> Parameters { get; init; } = new Dictionary<string, string?>();
}
