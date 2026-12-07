using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Reeve.Contracts;

/// <summary>The values of <see cref="ObjectStorageProviderDto.Kind"/>.</summary>
public static class ObjectStorageProviderKinds
{
    public const string Database = "database";
    public const string Filesystem = "filesystem";
    public const string S3 = "s3";
}

/// <summary>The values of <see cref="ObjectStorageProviderDto.Origin"/>.</summary>
public static class ObjectStorageProviderOrigins
{
    public const string BuiltIn = "builtIn";
    public const string Database = "database";
    public const string Managed = "managed";
}

public sealed record ObjectStorageBackendStateDto(
    string ActiveBackend,
    IReadOnlyList<ObjectStorageProviderDto> Providers,
    BackendHealthProbeResult Health);

public sealed record ObjectStorageProviderDto(
    string Name,
    string Kind,
    string Origin,
    string? RootPath,
    string? Endpoint,
    string? Region,
    string? Bucket,
    string? AccessKey,
    string? Prefix,
    bool ForcePathStyle,
    bool SecretKeySet);

public sealed record ObjectStorageProviderRequest
{
    [StringLength(63)]
    public string? Name { get; init; }

    [StringLength(16)]
    public string? Kind { get; init; }

    [StringLength(4096)]
    public string? RootPath { get; init; }

    [StringLength(2048)]
    public string? Endpoint { get; init; }

    [StringLength(64)]
    public string? Region { get; init; }

    [StringLength(63)]
    public string? Bucket { get; init; }

    [StringLength(256)]
    public string? AccessKey { get; init; }

    [StringLength(1024)]
    public string? SecretKey { get; init; }

    [StringLength(1024)]
    public string? Prefix { get; init; }

    public bool ForcePathStyle { get; init; }
}

public sealed record BackendHealthProbeResult(
    bool Ok,
    string? Error,
    long DurationMs);

public sealed record ObjectStorageMigrationStateDto(
    Guid? Id,
    string? Status,
    string? SourceBackend,
    string? TargetBackend,
    long? TotalObjects,
    long? CopiedObjects,
    string? Error,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc);

public sealed record SwitchBackendRequest(
    [StringLength(63)] string? TargetProvider,
    bool MigrateExistingData);

public sealed record SwitchBackendResult(Guid MigrationId, string Status);

public sealed record PurgeResult(long DeletedObjects);
