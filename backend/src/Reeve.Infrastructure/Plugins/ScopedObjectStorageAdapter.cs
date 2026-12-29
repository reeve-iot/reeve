using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.Plugins;

internal sealed class ScopedObjectStorageAdapter : IObjectStorage, ICopiedObjectStorage
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Func<IObjectStorageProvider, IObjectStorage> _namespaceSelector;

    public ScopedObjectStorageAdapter(IServiceScopeFactory scopeFactory, string pluginTypeId)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        if (string.IsNullOrEmpty(pluginTypeId))
            throw new ArgumentException("pluginTypeId must not be null or empty.", nameof(pluginTypeId));
        _namespaceSelector = provider => provider.ForPluginType(pluginTypeId);
    }

    private ScopedObjectStorageAdapter(IServiceScopeFactory scopeFactory, Func<IObjectStorageProvider, IObjectStorage> namespaceSelector)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _namespaceSelector = namespaceSelector;
    }

    public static ScopedObjectStorageAdapter ForCore(IServiceScopeFactory scopeFactory, string subsystem)
    {
        if (string.IsNullOrEmpty(subsystem))
            throw new ArgumentException("subsystem must not be null or empty.", nameof(subsystem));
        return new ScopedObjectStorageAdapter(scopeFactory, provider => provider.ForCore(subsystem));
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        return await store.ExistsAsync(key, ct).ConfigureAwait(false);
    }

    public async Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        return await store.GetMetadataAsync(key, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        return await store.GetBytesAsync(key, ct).ConfigureAwait(false);
    }

    public async Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        await store.PutBytesAsync(key, data, options, ct).ConfigureAwait(false);
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        var stream = await store.OpenReadAsync(key, ct).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        var ms = new MemoryStream();
        await using (stream.ConfigureAwait(false))
        {
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        }

        ms.Position = 0;
        return ms;
    }

    public async Task<bool> CopyToAsync(string key, Stream destination, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        return await store.CopyToAsync(key, destination, ct).ConfigureAwait(false);
    }

    public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        await store.PutStreamAsync(key, source, sizeHint, options, ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        return await store.DeleteAsync(key, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = StoreIn(scope);
        var keys = new List<string>();
        await foreach (var key in store.ListKeysAsync(keyPrefix, ct).ConfigureAwait(false))
        {
            keys.Add(key);
        }

        foreach (var key in keys)
        {
            yield return key;
        }
    }

    public ObjectStorageLimits Limits
    {
        get
        {
            using var scope = _scopeFactory.CreateScope();
            var store = StoreIn(scope);
            return store.Limits;
        }
    }

    private IObjectStorage StoreIn(IServiceScope scope)
        => _namespaceSelector(scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>());
}
