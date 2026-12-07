using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>Live gateway sessions (presence registry) plus recent handshake failures (diagnostics
/// read-model). An idle system returns empty lists + zero counts, never an error.</summary>
public sealed record WorkloadGatewayStatusResponse
{
    /// <summary>Instances with a CURRENTLY-registered live session, from the real presence registry.
    /// Authoritative — live connections, not a diagnostics guess.</summary>
    [JsonPropertyName("liveSessions")]
    public required IReadOnlyList<WorkloadGatewaySessionDto> LiveSessions { get; init; }

    /// <summary>The count of <see cref="LiveSessions"/> — the authoritative live-connection count.</summary>
    [JsonPropertyName("liveSessionCount")]
    public required int LiveSessionCount { get; init; }

    /// <summary>Instances whose LAST recorded attempt was a handshake failure, most-recent first.
    /// Empty when nothing has failed or no diagnostics recorded.</summary>
    [JsonPropertyName("recentHandshakeFailures")]
    public required IReadOnlyList<WorkloadHandshakeFailureDto> RecentHandshakeFailures { get; init; }

    /// <summary>A diagnostics-derived LAST-KNOWN count, explicitly NOT a live socket count — see
    /// <see cref="LiveSessionCount"/> for that.</summary>
    [JsonPropertyName("lastSeenConnectedFromDiagnostics")]
    public required int LastSeenConnectedFromDiagnostics { get; init; }

    /// <summary>Total number of instances that have any recorded diagnostics row (the aggregate's denominator).</summary>
    [JsonPropertyName("totalInstancesWithDiagnostics")]
    public required int TotalInstancesWithDiagnostics { get; init; }
}

/// <summary>One live gateway session projected from the presence registry. Carries the HELLO-captured
/// identity anchors + liveness — never any token/socket material.</summary>
public sealed record WorkloadGatewaySessionDto
{
    [JsonPropertyName("instanceId")]
    public required Guid InstanceId { get; init; }

    /// <summary>The server-assigned per-connection session id (diagnostics / supersede accounting).</summary>
    [JsonPropertyName("sessionId")]
    public required Guid SessionId { get; init; }

    /// <summary>The sidecar's declared app version from HELLO.</summary>
    [JsonPropertyName("appVersion")]
    public required string AppVersion { get; init; }

    /// <summary>The <c>REEVE_SPEC_HASH</c> the sidecar echoed in HELLO.</summary>
    [JsonPropertyName("specHash")]
    public required string SpecHash { get; init; }

    /// <summary>When this session's HELLO was accepted (UTC).</summary>
    [JsonPropertyName("connectedAtUtc")]
    public required DateTimeOffset ConnectedAtUtc { get; init; }

    /// <summary>The most recent inbound-frame timestamp (heartbeat liveness), UTC.</summary>
    [JsonPropertyName("lastActivityUtc")]
    public required DateTimeOffset LastActivityUtc { get; init; }
}

/// <summary>One instance whose last recorded attempt was a handshake failure, projected from the
/// diagnostics read-model. Attempt state + disconnect cause ride as their enum string names.</summary>
public sealed record WorkloadHandshakeFailureDto
{
    [JsonPropertyName("instanceId")]
    public required Guid InstanceId { get; init; }

    /// <summary>The failing last-attempt state as its enum string name (e.g. <c>Unauthorized401BadToken</c>).</summary>
    [JsonPropertyName("lastAttemptState")]
    public required string LastAttemptState { get; init; }

    /// <summary>A short human-readable reason for the failed attempt, or null.</summary>
    [JsonPropertyName("lastAttemptDetail")]
    public string? LastAttemptDetail { get; init; }

    /// <summary>When the failing attempt was recorded (UTC), or null.</summary>
    [JsonPropertyName("lastAttemptAtUtc")]
    public DateTimeOffset? LastAttemptAtUtc { get; init; }

    /// <summary>The last recorded disconnect cause as its enum string name (may be <c>None</c>).</summary>
    [JsonPropertyName("lastDisconnectCause")]
    public required string LastDisconnectCause { get; init; }

    /// <summary>When the last disconnect was recorded (UTC), or null.</summary>
    [JsonPropertyName("lastDisconnectAtUtc")]
    public DateTimeOffset? LastDisconnectAtUtc { get; init; }
}
