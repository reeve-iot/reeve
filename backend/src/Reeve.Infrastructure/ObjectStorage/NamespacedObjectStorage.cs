using System.Runtime.CompilerServices;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class NamespacedObjectStorage : IObjectStorage
{
    private readonly IObjectStorageGate _gate;
    private readonly string _namespace;

    public NamespacedObjectStorage(IObjectStorageGate gate, string @namespace)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        ObjectStorageKeyValidator.ValidateNamespace(@namespace, nameof(@namespace));
        _namespace = @namespace;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        return await GetMetadataAsync(key, ct).ConfigureAwait(false) is not null;
    }

    public async Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        await using var lease = await _gate.EnterAsync(mutating: false, ct).ConfigureAwait(false);
        using var ambientLease = ObjectStorageLease.EnterAmbientScope();
        var meta = await lease.Backend.GetMetadataAsync(_namespace, key, ct).ConfigureAwait(false);
        await lease.CompleteAsync(ct).ConfigureAwait(false);
        return meta;
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        await using var lease = await _gate.EnterAsync(mutating: false, ct).ConfigureAwait(false);
        using var ambientLease = ObjectStorageLease.EnterAmbientScope();
        var stream = await lease.Backend.OpenReadAsync(_namespace, key, ct).ConfigureAwait(false);
        if (stream is null)
        {
            await lease.CompleteAsync(ct).ConfigureAwait(false);
            return null;
        }

        byte[] bytes;
        await using (stream.ConfigureAwait(false))
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
            bytes = ms.ToArray();
        }

        await lease.CompleteAsync(ct).ConfigureAwait(false);
        return bytes;
    }

    public async Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        await using var lease = await _gate.EnterAsync(mutating: true, ct).ConfigureAwait(false);
        using var ambientLease = ObjectStorageLease.EnterAmbientScope();
        ObjectStorageKeyValidator.ValidateSize(data.Length, lease.Backend.MaxObjectSizeBytes, nameof(data));

        var sensitive = options?.Sensitive ?? false;
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        await lease.Backend.WriteAsync(_namespace, key, ms, data.Length, sensitive, ct).ConfigureAwait(false);
        await lease.CompleteAsync(ct).ConfigureAwait(false);
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        await using var lease = await _gate.EnterAsync(mutating: false, ct).ConfigureAwait(false);
        using var ambientLease = ObjectStorageLease.EnterAmbientScope();
        var stream = await lease.Backend.OpenReadAsync(_namespace, key, ct).ConfigureAwait(false);
        await lease.CompleteAsync(ct).ConfigureAwait(false);
        return stream;
    }

    public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(source);
        await using var lease = await _gate.EnterAsync(mutating: true, ct).ConfigureAwait(false);
        using var ambientLease = ObjectStorageLease.EnterAmbientScope();
        if (sizeHint is { } hint)
        {
            ObjectStorageKeyValidator.ValidateSize(hint, lease.Backend.MaxObjectSizeBytes, nameof(sizeHint));
        }

        var sensitive = options?.Sensitive ?? false;
        await lease.Backend.WriteAsync(_namespace, key, source, sizeHint, sensitive, ct).ConfigureAwait(false);
        await lease.CompleteAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        await using var lease = await _gate.EnterAsync(mutating: true, ct).ConfigureAwait(false);
        using var ambientLease = ObjectStorageLease.EnterAmbientScope();
        var deleted = await lease.Backend.DeleteAsync(_namespace, key, ct).ConfigureAwait(false);
        await lease.CompleteAsync(ct).ConfigureAwait(false);
        return deleted;
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKeyPrefix(keyPrefix);

        var keys = new List<string>();
        await using (var lease = await _gate.EnterAsync(mutating: false, ct).ConfigureAwait(false))
        {
            using var ambientLease = ObjectStorageLease.EnterAmbientScope();
            await foreach (var row in lease.Backend.EnumerateAsync(_namespace, ct).ConfigureAwait(false))
            {
                if (keyPrefix is null || row.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
                {
                    keys.Add(row.Key);
                }
            }

            await lease.CompleteAsync(ct).ConfigureAwait(false);
        }

        foreach (var key in keys)
        {
            yield return key;
        }
    }

    public ObjectStorageLimits Limits => new(_gate.CurrentBackendHint.MaxObjectSizeBytes);
}
