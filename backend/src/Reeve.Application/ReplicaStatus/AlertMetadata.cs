using System.Text.Json.Serialization;

namespace Reeve.Application.ReplicaStatus;

internal sealed record ReplicasAlertMetadata(
    [property: JsonPropertyName("replicas")] IReadOnlyList<string> Replicas);

internal sealed record PluginFaultAlertMetadata(
    [property: JsonPropertyName("replicas")] IReadOnlyList<string> Replicas,
    [property: JsonPropertyName("pluginTypeId")] string PluginTypeId);

internal sealed record RaisedAlertMetadata(
    [property: JsonPropertyName("replicas")] IReadOnlyList<string> Replicas,
    [property: JsonPropertyName("raisedAtUtc")] DateTimeOffset RaisedAtUtc);

internal sealed record RefusedAlertMetadata(
    [property: JsonPropertyName("replicas")] IReadOnlyList<string> Replicas,
    [property: JsonPropertyName("refusedAtUtc")] DateTimeOffset RefusedAtUtc);

internal sealed record PoolAlertMetadata(
    [property: JsonPropertyName("replicas")] IReadOnlyList<string> Replicas,
    [property: JsonPropertyName("poolId")] string PoolId,
    [property: JsonPropertyName("lostEverywhere"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LostEverywhere = false);

internal sealed record PoolDegradedAlertMetadata(
    [property: JsonPropertyName("poolId")] string PoolId,
    [property: JsonPropertyName("active")] int Active,
    [property: JsonPropertyName("replicas")] int Replicas,
    [property: JsonPropertyName("sinceUtc")] DateTimeOffset SinceUtc);
