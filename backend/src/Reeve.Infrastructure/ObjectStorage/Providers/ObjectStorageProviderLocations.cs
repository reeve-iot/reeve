namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal static class ObjectStorageProviderLocations
{
    private const string AwsEndpoint = "aws";

    public static bool Overlap(ObjectStorageProviderDefinition first, ObjectStorageProviderDefinition second) =>
        first.Kind == second.Kind && first.Kind switch
        {
            ObjectStorageProviderKind.Filesystem => RootsOverlap(first.RootPath, second.RootPath),
            ObjectStorageProviderKind.S3 => BucketsOverlap(first, second),
            _ => false,
        };

    public static string Describe(ObjectStorageProviderDefinition provider) => provider.Kind switch
    {
        ObjectStorageProviderKind.Filesystem => $"filesystem root '{provider.RootPath}'",
        ObjectStorageProviderKind.S3 =>
            $"S3 bucket '{provider.Bucket}' at '{(string.IsNullOrWhiteSpace(provider.Endpoint) ? "default endpoint" : provider.Endpoint)}' prefix '{provider.Prefix}'",
        _ => "the database",
    };

    private static bool RootsOverlap(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
        {
            return false;
        }

        var left = WithTrailingSeparator(Path.GetFullPath(first.Trim()));
        var right = WithTrailingSeparator(Path.GetFullPath(second.Trim()));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return left.StartsWith(right, comparison) || right.StartsWith(left, comparison);
    }

    private static string WithTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static bool BucketsOverlap(ObjectStorageProviderDefinition first, ObjectStorageProviderDefinition second)
    {
        if (!string.Equals(Endpoint(first), Endpoint(second), StringComparison.Ordinal)
            || !string.Equals(first.Bucket?.Trim(), second.Bucket?.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        var left = Prefix(first);
        var right = Prefix(second);
        return left.Length == 0 || right.Length == 0
            || (left + "/").StartsWith(right + "/", StringComparison.Ordinal)
            || (right + "/").StartsWith(left + "/", StringComparison.Ordinal);
    }

    private static string Endpoint(ObjectStorageProviderDefinition provider)
    {
        var raw = (provider.Endpoint ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return AwsEndpoint;
        }

        var candidate = raw.Contains("://", StringComparison.Ordinal) ? raw : "https://" + raw;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return raw.TrimEnd('/').ToLowerInvariant();
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.EndsWith(".amazonaws.com", StringComparison.Ordinal) || host.EndsWith(".amazonaws.com.cn", StringComparison.Ordinal))
        {
            return AwsEndpoint;
        }

        return $"{host}:{uri.Port}{uri.AbsolutePath.TrimEnd('/')}";
    }

    private static string Prefix(ObjectStorageProviderDefinition provider) =>
        (provider.Prefix ?? string.Empty).Trim().Trim('/');
}
