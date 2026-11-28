using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed record WorkloadCommandNudge(
    [property: JsonPropertyName("instanceId")] Guid InstanceId,
    [property: JsonPropertyName("commandId")] Guid CommandId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId);

public sealed record WorkloadCommandCompletedNudge(
    [property: JsonPropertyName("instanceId")] Guid InstanceId,
    [property: JsonPropertyName("commandId")] Guid CommandId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId);

public sealed record WorkloadSessionTerminateNudge(
    [property: JsonPropertyName("instanceId")] Guid InstanceId,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("superseded")] bool Superseded = false);

public sealed record WorkloadFrameNudge(
    [property: JsonPropertyName("instanceId")] Guid InstanceId,
    [property: JsonPropertyName("frameJson")] string FrameJson);
