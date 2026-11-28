using System.Text.Json.Serialization;

namespace Reeve.Contracts.Workloads;

/// <summary>A workload token's metadata. The raw token is never part of it.</summary>
public sealed record WorkloadTokenInfo(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("instanceId")] Guid InstanceId,
    [property: JsonPropertyName("prefix")] string Prefix,
    [property: JsonPropertyName("createdAtUtc")] DateTimeOffset CreatedAtUtc,
    [property: JsonPropertyName("expiresAtUtc")] DateTimeOffset? ExpiresAtUtc,
    [property: JsonPropertyName("revokedAtUtc")] DateTimeOffset? RevokedAtUtc,
    [property: JsonPropertyName("isActive")] bool IsActive);

/// <summary>Rotate response: the new raw token (shown once) plus its <see cref="WorkloadTokenInfo"/> metadata.
/// The raw token appears only here and is never re-served.</summary>
public sealed record WorkloadTokenRotateResponse(
    [property: JsonPropertyName("rawToken")] string RawToken,
    [property: JsonPropertyName("token")] WorkloadTokenInfo Token);
