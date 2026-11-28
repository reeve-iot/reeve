using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

internal static class TestObjectStorageProviderHelpers
{
    public static ObjectStorageProvider CreateProvider(IObjectStorageBackend backend) =>
        new(new FixedBackendGate(backend));

    private sealed class FixedBackendGate(IObjectStorageBackend backend) : IObjectStorageGate
    {
        public IObjectStorageBackend CurrentBackendHint => backend;

        public Task<ObjectStorageLease> EnterAsync(bool mutating, CancellationToken ct) =>
            Task.FromResult(new ObjectStorageLease(backend, owned: null, ownedContext: null, mutating));
    }
}
