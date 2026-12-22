namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal interface IObjectStorageBackendResolver
{
    IObjectStorageBackend? ResolveByName(string backendName);
}
