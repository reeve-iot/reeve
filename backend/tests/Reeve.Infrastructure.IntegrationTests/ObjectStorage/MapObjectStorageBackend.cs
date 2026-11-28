using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal sealed class MapObjectStorageBackend(ConcurrentDictionary<(string Ns, string Key), byte[]> store) : IObjectStorageBackend
{
    public string Name => "map";

    public long MaxObjectSizeBytes => long.MaxValue;

    public Func<string, string, CancellationToken, Task>? BeforeRead { get; init; }

    public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
        Task.FromResult(store.TryGetValue((ns, key), out var bytes)
            ? new ObjectMetadata(key, bytes.Length, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
            : null);

    public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
    {
        if (BeforeRead is { } beforeRead)
        {
            await beforeRead(ns, key, ct);
        }

        return store.TryGetValue((ns, key), out var bytes) ? new MemoryStream(bytes) : null;
    }

    public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
    {
        using var copy = new MemoryStream();
        await data.CopyToAsync(copy, ct);
        store[(ns, key)] = copy.ToArray();
    }

    public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => Task.FromResult(store.TryRemove((ns, key), out _));

    public async IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
        string? ns = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        foreach (var entry in store.ToArray())
        {
            yield return (entry.Key.Ns, entry.Key.Key, entry.Value.Length, false);
        }
    }
}

internal sealed class MapBackendResolver(IReadOnlyDictionary<string, IObjectStorageBackend> backends) : IObjectStorageBackendResolver
{
    public IObjectStorageBackend Resolve() => throw new NotSupportedException();

    public IObjectStorageBackend? ResolveByName(string backendName) => backends.GetValueOrDefault(backendName);

    public IReadOnlySet<string> RegisteredBackendNames => backends.Keys.ToHashSet(StringComparer.Ordinal);
}

internal sealed class KeyedBackendResolver(IServiceProvider scope, MigrationStatusCache cache, IEnumerable<string> names) : IObjectStorageBackendResolver
{
    private readonly IReadOnlySet<string> _names = names.ToHashSet(StringComparer.Ordinal);

    public IObjectStorageBackend Resolve() =>
        ResolveByName(cache.ActiveBackend)
            ?? throw new InvalidOperationException($"The active object-storage provider '{cache.ActiveBackend}' has no definition.");

    public IObjectStorageBackend? ResolveByName(string backendName) =>
        string.IsNullOrEmpty(backendName) ? null : scope.GetKeyedService<IObjectStorageBackend>(backendName);

    public IReadOnlySet<string> RegisteredBackendNames => _names;
}
