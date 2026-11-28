using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

internal sealed class ObjectStorageBackendRegistry(
    ObjectStorageProviderCatalog catalog,
    ObjectStorageEncryptor encryptor,
    BackendCapReader capReader,
    IS3ClientFactory s3ClientFactory,
    ILoggerFactory loggerFactory) : IDisposable
{
    private readonly ConcurrentDictionary<(string Name, ObjectStorageProviderKind Kind), IObjectStorageBackend> _instances = new();

    public IReadOnlySet<string> Names => catalog.Current.Providers.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    public IObjectStorageBackend? Resolve(IServiceProvider scope, string name)
    {
        if (catalog.Find(name) is not { } provider)
        {
            return null;
        }

        return provider.Kind switch
        {
            ObjectStorageProviderKind.Database => scope.GetKeyedService<IObjectStorageBackend>(ObjectStorageProviderNames.Database),
            _ => _instances.GetOrAdd((provider.Name, provider.Kind), key => Create(key.Name, key.Kind)),
        };
    }

    public void Dispose()
    {
        foreach (var instance in _instances.Values)
        {
            (instance as IDisposable)?.Dispose();
        }

        _instances.Clear();
    }

    private IObjectStorageBackend Create(string name, ObjectStorageProviderKind kind) => kind switch
    {
        ObjectStorageProviderKind.Filesystem => new FilesystemObjectStorageBackend(
            new FilesystemBackendConfigReader(name, catalog), encryptor, capReader,
            loggerFactory.CreateLogger<FilesystemObjectStorageBackend>(), name: name),
        ObjectStorageProviderKind.S3 => new S3ObjectStorageBackend(
            new S3BackendConfigReader(name, catalog), encryptor, capReader,
            loggerFactory.CreateLogger<S3ObjectStorageBackend>(), s3ClientFactory, name: name),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
