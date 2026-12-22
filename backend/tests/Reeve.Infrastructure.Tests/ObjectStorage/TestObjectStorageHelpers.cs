using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

internal static class TestObjectStorageHelpers
{
    public static ObjectStorageStateCache StateOf(string activeBackend = "db", string? switchStatus = null) =>
        new(_ => Task.FromResult(new ObjectStorageState(activeBackend, switchStatus is null ? null : Guid.NewGuid(), switchStatus)));

    public sealed class FixedBackendResolver(IObjectStorageBackend backend) : IObjectStorageBackendResolver
    {
        public IObjectStorageBackend? ResolveByName(string backendName) => backend;
    }

    public static ObjectStorageProvider CreateProvider(IObjectStorageBackend backend) =>
        new(StateOf(), new FixedBackendResolver(backend));
}
