using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>The values of <see cref="SecretProviderDto.HealthStatus"/>.</summary>
public static class SecretProviderHealthStatuses
{
    public const string Healthy = "healthy";
    public const string Degraded = "degraded";
    public const string Unknown = "unknown";
}

/// <summary>The values of <see cref="StoredSecretLocationDto.Kind"/>.</summary>
public static class StoredSecretLocationKinds
{
    public const string Plugin = "plugin";
    public const string Workload = "workload";
}

/// <summary>The values of <see cref="StoredSecretInventoryItemDto.Status"/>.</summary>
public static class StoredSecretStatuses
{
    public const string StoredValue = "stored_value";
    public const string Unsupported = "unsupported";
    public const string Unreadable = "unreadable";
}

/// <summary>The values of <see cref="StoredSecretBindResponseDto.Outcome"/>.</summary>
public static class StoredSecretBindOutcomes
{
    public const string Match = "match";
    public const string Mismatch = "mismatch";
    public const string Unresolved = "unresolved";
    public const string PolicyRefused = "policyRefused";
    public const string Unreadable = "unreadable";
    public const string NotStoredValue = "notStoredValue";
    public const string AlreadyReference = "alreadyReference";
    public const string ConcurrentChange = "concurrentChange";
    public const string ActiveUpdate = "activeUpdate";
    public const string ValidationRefused = "validationRefused";
    public const string HostRefused = "hostRefused";
    public const string Unsupported = "unsupported";
}

public sealed record SecretProviderDto(
    string Id,
    string Type,
    IReadOnlyList<string> AllowedPrefixes,
    bool SupportsListing,
    bool SupportsVersions)
{
    public string? Address { get; init; }
    public string? KvMount { get; init; }
    public string? AuthMethod { get; init; }
    public string? AuthRole { get; init; }
    public string? AuthMountPath { get; init; }
    public string? CaSource { get; init; }
    public DateTimeOffset? LastCheckedAt { get; init; }
    public string HealthStatus { get; init; } = SecretProviderHealthStatuses.Unknown;
    public string? HealthReason { get; init; }
    public DateTimeOffset? NextRenewalAt { get; init; }
}

public sealed record SecretProvidersResponseDto(
    IReadOnlyList<SecretProviderDto> Providers,
    bool RequireReferences)
{
    public int? UnresolvedReferenceCount { get; init; }
    public DateTimeOffset? UnresolvedReferencesAsOf { get; init; }
}

public sealed record SecretProviderPolicyDto(bool RequireReferences);

public sealed record SecretProviderTestRequestDto(string Path, string Key, string? Version = null);

public sealed record SecretProviderTestResponseDto(bool Resolved, int? Length, string ErrorKind);

public sealed record StoredSecretLocationDto(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? InstanceId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FieldName = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? WorkloadId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ParameterName { get; init; }
}

public sealed record StoredSecretInventoryItemDto(
    StoredSecretLocationDto Location,
    string InstanceName,
    string OwnerName,
    string? PluginTypeId,
    string? WorkloadId,
    string Status);

public sealed record StoredSecretRevealRequestDto(StoredSecretLocationDto Location, string StepUpToken);

public sealed record StoredSecretRevealResponseDto(string Value);

public sealed record StoredSecretBindRequestDto(StoredSecretLocationDto Location, string Reference);

public sealed record StoredSecretBindResponseDto(string Outcome);
