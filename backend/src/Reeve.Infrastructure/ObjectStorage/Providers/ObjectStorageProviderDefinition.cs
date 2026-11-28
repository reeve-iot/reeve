using System.Text.RegularExpressions;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public enum ObjectStorageProviderKind
{
    Database = 0,
    Filesystem = 1,
    S3 = 2,
}

public enum ObjectStorageProviderOrigin
{
    BuiltIn = 0,
    Database = 1,
    Managed = 2,
}

public sealed record ObjectStorageProviderDefinition
{
    public required string Name { get; init; }

    public required ObjectStorageProviderKind Kind { get; init; }

    public ObjectStorageProviderOrigin Origin { get; init; } = ObjectStorageProviderOrigin.Database;

    public string? RootPath { get; init; }

    public string? Endpoint { get; init; }

    public string? Region { get; init; }

    public string? Bucket { get; init; }

    public string? AccessKey { get; init; }

    public string? SecretKey { get; init; }

    public string? Prefix { get; init; }

    public bool ForcePathStyle { get; init; }

    public static ObjectStorageProviderDefinition BuiltInDatabase { get; } = new()
    {
        Name = ObjectStorageProviderNames.Database,
        Kind = ObjectStorageProviderKind.Database,
        Origin = ObjectStorageProviderOrigin.BuiltIn,
    };

    public override string ToString() => $"ObjectStorageProvider {{ Name = {Name}, Kind = {Kind}, Origin = {Origin} }}";
}

public sealed record ObjectStorageConfig(IReadOnlyList<ObjectStorageProviderDefinition> Providers)
{
    public ObjectStorageProviderDefinition? Find(string name) =>
        Providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
}

public static partial class ObjectStorageProviderNames
{
    public const string Database = "db";

    public const string Filesystem = "fs";

    public const string S3 = "s3";

    public static bool IsValid(string? name) => name is not null && SlugPattern().IsMatch(name);

    public static string DefaultNameOf(ObjectStorageProviderKind kind) => kind switch
    {
        ObjectStorageProviderKind.Database => Database,
        ObjectStorageProviderKind.Filesystem => Filesystem,
        ObjectStorageProviderKind.S3 => S3,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex SlugPattern();
}
