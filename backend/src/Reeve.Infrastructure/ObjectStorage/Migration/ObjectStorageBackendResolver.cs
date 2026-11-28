using Reeve.Infrastructure.ObjectStorage.Providers;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageBackendResolver : IObjectStorageBackendResolver
{
    private readonly IServiceProvider _serviceProvider;
    private readonly MigrationStatusCache _cache;
    private readonly ObjectStorageBackendRegistry _registry;

    public ObjectStorageBackendResolver(
        IServiceProvider serviceProvider,
        MigrationStatusCache cache,
        ObjectStorageBackendRegistry registry)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public IReadOnlySet<string> RegisteredBackendNames => _registry.Names;

    public IObjectStorageBackend Resolve()
    {
        var name = _cache.ActiveBackend;
        return ResolveByName(name)
            ?? throw new InvalidOperationException($"The active object-storage provider '{name}' has no definition.");
    }

    public IObjectStorageBackend? ResolveByName(string backendName)
    {
        if (string.IsNullOrEmpty(backendName))
        {
            return null;
        }

        return _registry.Resolve(_serviceProvider, backendName);
    }
}
