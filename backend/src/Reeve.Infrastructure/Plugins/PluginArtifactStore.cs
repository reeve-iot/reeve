using System.Security.Cryptography;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginArtifactStore
{
    long MaxArtifactBytes { get; }

    Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default);

    Task<bool> CopyToAsync(string digest, Stream destination, CancellationToken cancellationToken = default);

    Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default);
}

public sealed class PluginArtifactStore(IObjectStorage storage) : IPluginArtifactStore
{
    public const string KeyPrefix = "sha256/";

    private const string DigestPrefix = "sha256:";

    private const int DigestHexLength = 64;

    public long MaxArtifactBytes => storage.Limits.MaxObjectSizeBytes;

    public static string KeyFor(string digest) => KeyPrefix + Normalize(digest);

    public async Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = Normalize(digest);
        var key = KeyPrefix + normalized;

        var maxObjectSizeBytes = MaxArtifactBytes;
        if (content.LongLength > maxObjectSizeBytes)
        {
            throw new PluginArtifactTooLargeException(normalized, content.LongLength, maxObjectSizeBytes);
        }

        var actualDigest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(actualDigest, normalized, StringComparison.Ordinal))
        {
            throw new PluginArtifactDigestMismatchException(normalized, actualDigest);
        }

        using var source = new MemoryStream(content, writable: false);
        try
        {
            await storage.PutStreamAsync(key, source, content.LongLength, options: null, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectStorageMigrationInProgressException ex)
        {
            throw new PluginArtifactStoreMigratingException(normalized, ex);
        }

        var metadata = await storage.GetMetadataAsync(key, cancellationToken).ConfigureAwait(false);
        if (metadata is null || metadata.SizeBytes != content.LongLength)
        {
            throw new PluginArtifactNotStoredException(normalized, key, content.LongLength, metadata?.SizeBytes);
        }
    }

    public Task<bool> CopyToAsync(string digest, Stream destination, CancellationToken cancellationToken = default)
        => storage.CopyToAsync(KeyFor(digest), destination, cancellationToken);

    public async Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default)
        => (await storage.GetMetadataAsync(KeyFor(digest), cancellationToken).ConfigureAwait(false))?.UpdatedUtc;

    public Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default)
        => storage.DeleteAsync(KeyFor(digest), cancellationToken);

    public static bool TryNormalizeDigest(string? digest, out string normalized)
    {
        var value = digest?.Trim() ?? string.Empty;
        if (value.StartsWith(DigestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[DigestPrefix.Length..];
        }

        normalized = value.ToLowerInvariant();
        return normalized.Length == DigestHexLength && normalized.All(char.IsAsciiHexDigit);
    }

    private static string Normalize(string digest)
    {
        if (!TryNormalizeDigest(digest, out var normalized))
        {
            throw new ArgumentException(
                $"A plugin artifact digest must be {DigestHexLength} hexadecimal characters, optionally prefixed with '{DigestPrefix}'.",
                nameof(digest));
        }

        return normalized;
    }
}

public sealed class PluginArtifactTooLargeException(string digest, long sizeBytes, long maxObjectSizeBytes)
    : PluginInstallFailedException(
        ArtifactTooLargeReason,
        $"Plugin artifact {digest} is {sizeBytes} bytes, which exceeds the active object storage backend's maximum object size of {maxObjectSizeBytes} bytes. " +
        "Raise that backend's cap under the object_storage / backend_caps runtime setting, or switch to a backend with a larger cap, then install again.")
{
    public const string ArtifactTooLargeReason = "artifact_too_large";

    public long SizeBytes { get; } = sizeBytes;

    public long MaxObjectSizeBytes { get; } = maxObjectSizeBytes;
}

public sealed class PluginArtifactNotStoredException(string digest, string key, long expectedSizeBytes, long? actualSizeBytes)
    : PluginInstallFailedException(
        ArtifactNotStoredReason,
        $"Plugin artifact {digest} was written to object storage under '{key}' but reading it back found " +
        (actualSizeBytes is null ? "no object" : $"{actualSizeBytes} bytes instead of {expectedSizeBytes}") +
        ". The install was refused rather than recorded, because a recorded install whose artifact is missing cannot be repaired from another replica. Check the object storage backend's health and retry.")
{
    public const string ArtifactNotStoredReason = "artifact_not_stored";
}

public sealed class PluginArtifactDigestMismatchException(string expectedDigest, string actualDigest)
    : PluginInstallFailedException(
        ArtifactDigestMismatchReason,
        $"Plugin artifact content was to be stored under digest {expectedDigest}, but the bytes supplied hash to {actualDigest}. " +
        "The key is the artifact's own sha256, so storing these bytes under it would make every later check against that key meaningless. " +
        "This compares only the bytes handed to the store against the key; it says nothing about whether the backend keeps them intact. " +
        "Re-download the artifact and install again.")
{
    public const string ArtifactDigestMismatchReason = "artifact_digest_mismatch";

    public string ExpectedDigest { get; } = expectedDigest;

    public string ActualDigest { get; } = actualDigest;
}

public sealed class PluginArtifactStoreMigratingException(string digest, Exception innerException)
    : PluginInstallFailedException(
        ArtifactStoreMigratingReason,
        $"Plugin artifact {digest} could not be stored because object storage is migrating between backends, and a migration blocks writes for as long as it runs. " +
        "This is temporary and nothing is wrong with the plugin: the install was refused rather than recorded, because a recorded install whose artifact is missing cannot be repaired from another replica. " +
        "Wait for the object storage migration to finish, then install again.",
        innerException)
{
    public const string ArtifactStoreMigratingReason = "artifact_store_migrating";
}
