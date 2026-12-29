using System.Runtime.CompilerServices;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class NamespacedObjectStorage : IObjectStorage, ICopiedObjectStorage
{
    private readonly ObjectStorageStateCache _states;
    private readonly IObjectStorageBackendResolver _backends;
    private readonly string _namespace;

    public NamespacedObjectStorage(
        ObjectStorageStateCache states, IObjectStorageBackendResolver backends, string @namespace)
    {
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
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
        var backend = await ActiveAsync(ct).ConfigureAwait(false);
        return await backend.GetMetadataAsync(_namespace, key, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        var backend = await ActiveAsync(ct).ConfigureAwait(false);
        var stream = await backend.OpenReadAsync(_namespace, key, ct).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        byte[] bytes;
        await using (stream.ConfigureAwait(false))
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
            bytes = ms.ToArray();
        }

        return bytes;
    }

    public async Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        var backend = await WritableAsync(ct).ConfigureAwait(false);
        ObjectStorageKeyValidator.ValidateSize(data.Length, backend.MaxObjectSizeBytes, nameof(data));

        var sensitive = options?.Sensitive ?? false;
        using var ms = new MemoryStream(data.ToArray(), writable: false);
        await backend.WriteAsync(_namespace, key, ms, data.Length, sensitive, ct).ConfigureAwait(false);
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        var backend = await ActiveAsync(ct).ConfigureAwait(false);
        return await backend.OpenReadAsync(_namespace, key, ct).ConfigureAwait(false);
    }

    public async Task<bool> CopyToAsync(string key, Stream destination, CancellationToken ct)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        var backend = await ActiveAsync(ct).ConfigureAwait(false);
        return await backend.CopyToAsync(_namespace, key, destination, ct).ConfigureAwait(false);
    }

    public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        ArgumentNullException.ThrowIfNull(source);
        var backend = await WritableAsync(ct).ConfigureAwait(false);
        if (sizeHint is { } hint)
        {
            ObjectStorageKeyValidator.ValidateSize(hint, backend.MaxObjectSizeBytes, nameof(sizeHint));
        }

        var sensitive = options?.Sensitive ?? false;
        await backend.WriteAsync(_namespace, key, source, sizeHint, sensitive, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKey(key);
        var backend = await WritableAsync(ct).ConfigureAwait(false);
        return await backend.DeleteAsync(_namespace, key, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectStorageKeyValidator.ValidateKeyPrefix(keyPrefix);

        var keys = new List<string>();
        var backend = await ActiveAsync(ct).ConfigureAwait(false);
        await foreach (var row in backend.EnumerateAsync(_namespace, ct).ConfigureAwait(false))
        {
            if (keyPrefix is null || row.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                keys.Add(row.Key);
            }
        }

        foreach (var key in keys)
        {
            yield return key;
        }
    }

    public ObjectStorageLimits Limits => new(BackendOf(_states.Get()).MaxObjectSizeBytes);

    private async Task<IObjectStorageBackend> ActiveAsync(CancellationToken ct) =>
        BackendOf(await _states.GetAsync(ct).ConfigureAwait(false));

    private async Task<IObjectStorageBackend> WritableAsync(CancellationToken ct)
    {
        var state = await _states.GetAsync(ct).ConfigureAwait(false);
        return state.SwitchOpen ? throw new ObjectStorageMigrationInProgressException() : BackendOf(state);
    }

    private IObjectStorageBackend BackendOf(ObjectStorageState state) =>
        _backends.ResolveByName(state.ActiveBackend)
        ?? throw new InvalidOperationException(
            $"The active object-storage provider '{state.ActiveBackend}' has no definition.");
}
