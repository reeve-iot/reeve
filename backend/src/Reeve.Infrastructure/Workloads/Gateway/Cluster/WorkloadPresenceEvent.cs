using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public enum WorkloadPresenceEventKind
{
    SessionEstablished = 0,

    SessionClosed = 1,

    HeartbeatTimeout = 2
}

public sealed record WorkloadPresenceEvent(
    [property: JsonPropertyName("kind")] WorkloadPresenceEventKind Kind,
    [property: JsonPropertyName("instanceId")] Guid InstanceId,
    [property: JsonPropertyName("sessionId")] Guid SessionId,
    [property: JsonPropertyName("replicaId")] string ReplicaId,
    [property: JsonPropertyName("specHash")] string? SpecHash,
    [property: JsonPropertyName("appVersion")] string? AppVersion,
    [property: JsonPropertyName("occurredAtUtc")] DateTimeOffset OccurredAtUtc);
