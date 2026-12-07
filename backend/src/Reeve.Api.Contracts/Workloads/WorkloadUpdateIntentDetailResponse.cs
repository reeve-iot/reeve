using System.Text.Json.Serialization;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

/// <summary>The host detail view adds the current journal status and cohort size to the library intent.</summary>
public sealed record WorkloadUpdateIntentDetailResponse
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("pluginInstanceId")]
    public required Guid GroupInstanceId { get; init; }

    [JsonPropertyName("fromVersion")]
    public string? FromVersion { get; init; }

    [JsonPropertyName("toVersion")]
    public required string ToVersion { get; init; }

    [JsonPropertyName("phase")]
    public required string Phase { get; init; }

    [JsonPropertyName("currentStage")]
    public string? CurrentStage { get; init; }

    [JsonPropertyName("direction")]
    public required string Direction { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("isTerminal")]
    public required bool IsTerminal { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("walkFault")]
    public string? WalkFault { get; init; }

    [JsonPropertyName("walkFaultSinceUtc")]
    public DateTimeOffset? WalkFaultSinceUtc { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public required DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("phaseEnteredAtUtc")]
    public required DateTimeOffset PhaseEnteredAtUtc { get; init; }

    [JsonPropertyName("completedAtUtc")]
    public DateTimeOffset? CompletedAtUtc { get; init; }

    [JsonPropertyName("fromDigests")]
    public IReadOnlyDictionary<string, string?> FromDigests { get; init; } = new Dictionary<string, string?>();

    [JsonPropertyName("toDigests")]
    public IReadOnlyDictionary<string, string?> ToDigests { get; init; } = new Dictionary<string, string?>();

    [JsonPropertyName("steps")]
    public IReadOnlyList<WorkloadUpdateStepDto> Steps { get; init; } = [];

    [JsonPropertyName("evidence")]
    public WorkloadUpdateEvidenceResponse? Evidence { get; init; }

    [JsonPropertyName("pointOfNoReturn")]
    public WorkloadUpdatePointOfNoReturnDto? PointOfNoReturn { get; init; }

    [JsonPropertyName("currentStageStatus")]
    public WorkloadUpdateStageStatusDto? CurrentStageStatus { get; init; }

    [JsonPropertyName("cohortSize")]
    public int? CohortSize { get; init; }
}

/// <summary>The state and operator detail recorded for the current journal stage.</summary>
public sealed record WorkloadUpdateStageStatusDto
{
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}
