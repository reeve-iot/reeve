using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

internal sealed class InMemoryObjectStorageBackend : IObjectStorageBackend
{
    private readonly ConcurrentDictionary<(string Ns, string Key), Entry> _store = new();
    private readonly ObjectStorageEncryptor? _encryptor;
    private readonly TimeProvider _timeProvider;
    private readonly long _maxObjectSizeBytes;

    public InMemoryObjectStorageBackend(ObjectStorageEncryptor? encryptor = null, TimeProvider? timeProvider = null, long? maxObjectSizeBytes = null)
    {
        _encryptor = encryptor;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxObjectSizeBytes = maxObjectSizeBytes ?? ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes;
    }

    public string Name => "in-memory-test";

    public long MaxObjectSizeBytes => _maxObjectSizeBytes;

    public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        if (_store.TryGetValue((ns, key), out var entry))
        {
            return Task.FromResult<ObjectMetadata?>(new ObjectMetadata(key, entry.SizeBytes, entry.CreatedUtc, entry.UpdatedUtc));
        }

        return Task.FromResult<ObjectMetadata?>(null);
    }

    public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        if (!_store.TryGetValue((ns, key), out var entry))
        {
            return Task.FromResult<Stream?>(null);
        }

        var plaintext = entry.Sensitive && _encryptor is not null ? _encryptor.Decrypt(entry.Data) : entry.Data;
        return Task.FromResult<Stream?>(new MemoryStream(plaintext, writable: false));
    }

    public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(data);

        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await data.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            ObjectStorageKeyValidator.ValidateSize(total, _maxObjectSizeBytes, nameof(size));
            ms.Write(buffer, 0, read);
        }

        var plaintext = ms.ToArray();
        var payload = sensitive && _encryptor is not null ? _encryptor.Encrypt(plaintext) : plaintext;

        var now = _timeProvider.GetUtcNow();
        _store.AddOrUpdate(
            (ns, key),
            _ => new Entry(payload, plaintext.Length, sensitive, now, now),
            (_, existing) => existing with { Data = payload, SizeBytes = plaintext.Length, Sensitive = sensitive, UpdatedUtc = now });
    }

    public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateNamespace(ns);
        ObjectStorageKeyValidator.ValidateKey(key);

        var removed = _store.TryRemove((ns, key), out _);
        return Task.FromResult(removed);
    }

    public async IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
        string? ns = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (ns is not null)
        {
            ObjectStorageKeyValidator.ValidateNamespace(ns);
        }

        await Task.Yield();
        foreach (var entry in _store.OrderBy(e => e.Key.Ns).ThenBy(e => e.Key.Key))
        {
            ct.ThrowIfCancellationRequested();
            if (ns is null || entry.Key.Ns == ns)
            {
                yield return (entry.Key.Ns, entry.Key.Key, entry.Value.SizeBytes, entry.Value.Sensitive);
            }
        }
    }

    public byte[]? GetRawPayload(string ns, string key)
        => _store.TryGetValue((ns, key), out var entry) ? entry.Data : null;

    public bool? GetSensitiveFlag(string ns, string key)
        => _store.TryGetValue((ns, key), out var entry) ? entry.Sensitive : null;

    private sealed record Entry(byte[] Data, long SizeBytes, bool Sensitive, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc);
}
