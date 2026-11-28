namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal interface IObjectStorageBackendCapProvider
{
    long? GetMaxObjectSizeBytes(string backendName);
}
