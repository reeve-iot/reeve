using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>The 200 body for the session-diagnostics panel. Every field except <see cref="InstanceId"/> and
/// <see cref="CurlProbe"/> is nullable — a never-connected instance has no recorded attempt yet.</summary>
public sealed record WorkloadSessionDiagnosticsResponse
{
    /// <summary>The workload instance these diagnostics describe.</summary>
    [JsonPropertyName("instanceId")]
    public required Guid InstanceId { get; init; }

    /// <summary>The last observed connection-attempt outcome, as its enum string name (e.g. <c>SessionLive</c>).</summary>
    [JsonPropertyName("lastAttemptState")]
    public string? LastAttemptState { get; init; }

    /// <summary>When the last attempt outcome was recorded (UTC), or null when none.</summary>
    [JsonPropertyName("lastAttemptAtUtc")]
    public DateTimeOffset? LastAttemptAtUtc { get; init; }

    /// <summary>A short human-readable detail for the last attempt, or null.</summary>
    [JsonPropertyName("lastAttemptDetail")]
    public string? LastAttemptDetail { get; init; }

    /// <summary>The last observed disconnect cause, as its enum string name, or null when none.</summary>
    [JsonPropertyName("lastDisconnectCause")]
    public string? LastDisconnectCause { get; init; }

    /// <summary>When the last disconnect was recorded (UTC), or null when none.</summary>
    [JsonPropertyName("lastDisconnectAtUtc")]
    public DateTimeOffset? LastDisconnectAtUtc { get; init; }

    /// <summary>A short human-readable detail for the last disconnect, or null.</summary>
    [JsonPropertyName("lastDisconnectDetail")]
    public string? LastDisconnectDetail { get; init; }

    /// <summary>When this diagnostics row was last written (UTC), or null when no row exists yet.</summary>
    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset? UpdatedAtUtc { get; init; }

    /// <summary>A copy-paste <c>curl --include</c> upgrade probe carrying a placeholder the operator substitutes
    /// — the REAL token is never in this response.</summary>
    [JsonPropertyName("curlProbe")]
    public required string CurlProbe { get; init; }
}
