using System.Text.RegularExpressions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal static class ObjectStorageKeyValidator
{
    private static readonly Regex KeyRegex = new(
        ObjectStorageLimitDefaults.KeyPattern,
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public static void ValidateKey(string? key, string paramName = "key")
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ArgumentException("Object key must not be null or empty.", paramName);
        }

        if (key.Length > ObjectStorageLimitDefaults.MaxKeyLength)
        {
            throw new ArgumentException(
                $"Object key length {key.Length} exceeds the maximum of {ObjectStorageLimitDefaults.MaxKeyLength} characters.",
                paramName);
        }

        if (!KeyRegex.IsMatch(key))
        {
            throw new ArgumentException(
                $"Object key '{Truncate(key)}' does not match the required pattern {ObjectStorageLimitDefaults.KeyPattern}.",
                paramName);
        }
    }

    public static void ValidateKeyPrefix(string? prefix, string paramName = "keyPrefix")
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return;
        }

        if (prefix.Length > ObjectStorageLimitDefaults.MaxKeyLength)
        {
            throw new ArgumentException(
                $"Object key prefix length {prefix.Length} exceeds the maximum of {ObjectStorageLimitDefaults.MaxKeyLength} characters.",
                paramName);
        }

        if (!KeyRegex.IsMatch(prefix))
        {
            throw new ArgumentException(
                $"Object key prefix '{Truncate(prefix)}' does not match the required pattern {ObjectStorageLimitDefaults.KeyPattern}.",
                paramName);
        }
    }

    public static void ValidateNamespace(string? ns, string paramName = "ns")
    {
        if (string.IsNullOrEmpty(ns))
        {
            throw new ArgumentException("Object storage namespace must not be null or empty.", paramName);
        }

        if (ns.Length > ObjectStorageLimitDefaults.MaxKeyLength)
        {
            throw new ArgumentException(
                $"Object storage namespace length {ns.Length} exceeds the maximum of {ObjectStorageLimitDefaults.MaxKeyLength} characters.",
                paramName);
        }
    }

    public static void ValidateSize(long sizeBytes, long maxObjectSizeBytes, string paramName = "size")
    {
        if (sizeBytes < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, sizeBytes, "Object size must be non-negative.");
        }

        if (sizeBytes > maxObjectSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                sizeBytes,
                $"Object size {sizeBytes} bytes exceeds the maximum of {maxObjectSizeBytes} bytes.");
        }
    }

    private static string Truncate(string value)
        => value.Length <= 64 ? value : value[..64] + "…";
}
