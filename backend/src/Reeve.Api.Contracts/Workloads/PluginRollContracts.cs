using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>An update's plugin roll as the walk reads it: the current turn, how it ended, and the halt if there is
/// one. Retry must name <see cref="HaltId"/>.</summary>
public sealed record PluginRollResponse
{
    [JsonPropertyName("intentId")]
    public required Guid IntentId { get; init; }

    [JsonPropertyName("pluginTypeId")]
    public required string PluginTypeId { get; init; }

    [JsonPropertyName("targetVersion")]
    public required string TargetVersion { get; init; }

    [JsonPropertyName("turnId")]
    public required Guid TurnId { get; init; }

    /// <summary>The replica that holds or last held the turn; null before the first turn.</summary>
    [JsonPropertyName("replicaId")]
    public string? ReplicaId { get; init; }

    /// <summary><c>succeeded</c>, <c>failed</c>, <c>interrupted</c>, <c>did_not_run</c>, <c>unfinished</c> or
    /// <c>retried</c>; null before the first turn ends.</summary>
    [JsonPropertyName("outcome")]
    public string? Outcome { get; init; }

    [JsonPropertyName("outcomeReason")]
    public string? OutcomeReason { get; init; }

    /// <summary>A turn is running.</summary>
    [JsonPropertyName("live")]
    public required bool Live { get; init; }

    [JsonPropertyName("released")]
    public required bool Released { get; init; }

    /// <summary>Retry and Give up are refused before this time while the turn is unreleased.</summary>
    [JsonPropertyName("fenceBoundUtc")]
    public DateTimeOffset? FenceBoundUtc { get; init; }

    [JsonPropertyName("halted")]
    public required bool Halted { get; init; }

    /// <summary>The id Retry names: the written halt's, or an unfinished turn's.</summary>
    [JsonPropertyName("haltId")]
    public Guid? HaltId { get; init; }

    [JsonPropertyName("haltedReplicaId")]
    public string? HaltedReplicaId { get; init; }

    [JsonPropertyName("haltedReason")]
    public string? HaltedReason { get; init; }

    /// <summary>The faults at the target the halt covers, which a Retry acknowledges.</summary>
    [JsonPropertyName("faults")]
    public IReadOnlyList<PluginRollFault> Faults { get; init; } = [];

    [JsonPropertyName("retriedAtUtc")]
    public DateTimeOffset? RetriedAtUtc { get; init; }

    [JsonPropertyName("givenUp")]
    public required bool GivenUp { get; init; }

    [JsonPropertyName("givenUpBy")]
    public string? GivenUpBy { get; init; }

    [JsonPropertyName("givenUpAtUtc")]
    public DateTimeOffset? GivenUpAtUtc { get; init; }
}

/// <summary>One fault at the target a halt covers.</summary>
public sealed record PluginRollFault
{
    [JsonPropertyName("key")]
    public required string Key { get; init; }

    [JsonPropertyName("replicaId")]
    public required string ReplicaId { get; init; }

    [JsonPropertyName("latestSequence")]
    public required long LatestSequence { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
}

/// <summary>Retry names the halt the operator was shown; a halt that changed since answers 409 with the current one.</summary>
public sealed record PluginRollRetryRequest
{
    [JsonPropertyName("haltId")]
    public required Guid HaltId { get; init; }
}

/// <summary>An accepted Retry or Give up, and the row after it.</summary>
public sealed record PluginRollActionResponse
{
    [JsonPropertyName("intentId")]
    public required Guid IntentId { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("roll")]
    public PluginRollResponse? Roll { get; init; }
}
