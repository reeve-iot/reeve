using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal static class TestObjectStorageProviderHelpers
{
    public static ObjectStorageProvider CreateProvider(IObjectStorageBackend backend) =>
        new(
            new ObjectStorageStateCache(_ => Task.FromResult(new ObjectStorageState("db", null, null))),
            new MapBackendResolver(new Dictionary<string, IObjectStorageBackend> { ["db"] = backend }));
}
