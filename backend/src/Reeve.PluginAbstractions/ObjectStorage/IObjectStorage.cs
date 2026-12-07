namespace Reeve.PluginAbstractions.ObjectStorage;

/// <summary>Plugin-facing object-storage abstraction, scoped per-<c>PluginTypeId</c>. Namespace separation is
/// an API convenience, NOT a security sandbox: a native plugin is trusted code that runs in the pool process shared
/// by the native types assigned to it, and reaches the backend's storage through the host.</summary>
public interface IObjectStorage
{
    /// <summary>Returns true if an object exists at <paramref name="key"/>.</summary>
    Task<bool> ExistsAsync(string key, CancellationToken ct = default);

    /// <summary>Returns metadata for the object at <paramref name="key"/>, or null if missing.</summary>
    Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default);

    /// <summary>Reads the full object payload as bytes, or null if missing.</summary>
    Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default);

    /// <summary>Writes <paramref name="data"/> at <paramref name="key"/> (last-write-wins).</summary>
    Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default);

    /// <summary>Opens a read-only stream for the object at <paramref name="key"/>, or null if missing;
    /// the caller must dispose it.</summary>
    Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default);

    /// <summary>Writes a stream payload at <paramref name="key"/>. <paramref name="sizeHint"/> lets backends
    /// pre-validate; without it, streaming stops and throws at the 50 MB hard cap.</summary>
    Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default);

    /// <summary>Deletes the object at <paramref name="key"/>. Returns false if it did not exist.</summary>
    Task<bool> DeleteAsync(string key, CancellationToken ct = default);

    /// <summary>Streams keys in the plugin's namespace, optionally filtered by <paramref name="keyPrefix"/>.
    /// Order is implementation-defined.</summary>
    IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, CancellationToken ct = default);

    /// <summary>The active backend's cap (DB 50 MB, LocalFS/S3-compatible 5 GB by default; overridable via
    /// runtime settings). Cheap to read on every write — cached, no DB round-trip.</summary>
    ObjectStorageLimits Limits { get; }
}

/// <summary>Lightweight metadata about an object — no payload. <see cref="SizeBytes"/> is always the plaintext size.</summary>
public sealed record ObjectMetadata(string Key, long SizeBytes, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);

/// <summary>Options applied to write operations. <see cref="Sensitive"/> encrypts with AES-256-GCM via the
/// app's data-protection key ring; reads always return plaintext regardless of the flag.</summary>
public sealed record PutOptions(bool Sensitive = false);
