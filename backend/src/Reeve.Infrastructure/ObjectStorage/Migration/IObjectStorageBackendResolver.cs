namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal interface IObjectStorageBackendResolver
{
    IObjectStorageBackend Resolve();

    IObjectStorageBackend? ResolveByName(string backendName);

    IReadOnlySet<string> RegisteredBackendNames { get; }
}
