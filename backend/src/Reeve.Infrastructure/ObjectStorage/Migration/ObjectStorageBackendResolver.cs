using Reeve.Infrastructure.ObjectStorage.Providers;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageBackendResolver : IObjectStorageBackendResolver
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ObjectStorageBackendRegistry _registry;

    public ObjectStorageBackendResolver(IServiceProvider serviceProvider, ObjectStorageBackendRegistry registry)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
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
